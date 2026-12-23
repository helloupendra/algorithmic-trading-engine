using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Risk;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>One thing for the router to do: a paper fill to mirror, or a position to close.</summary>
/// <param name="PaperLots">The paper leg's lots (zero for a close the desk starts itself).</param>
/// <param name="Origin">"signal", "square-off" or "owner".</param>
/// <param name="PositionId">For a close the desk starts: the live position to close.</param>
public sealed record LiveIntent(
    long UserId,
    string StrategyName,
    long RunId,
    string RunSymbol,
    string Symbol,
    string Side,
    int PaperLots,
    decimal? PaperPrice,
    bool ClosedPosition,
    string Origin,
    string? Reason,
    string? SignalType,
    long? PositionId = null)
{
    public string Key => $"{UserId}|{StrategyName}";

    public static LiveIntent From(LiveBookedFill f) => new(
        f.UserId, f.StrategyName, f.RunId, f.RunSymbol, f.Symbol, f.Side.Trim().ToUpperInvariant(), f.Lots, f.PaperPrice,
        f.ClosedPosition, "signal", ReasonOf(f), f.SignalType);

    /// <summary>The system close's reason, else the strategy's own words from the signal's metadata.</summary>
    private static string? ReasonOf(LiveBookedFill f)
    {
        if (!string.IsNullOrWhiteSpace(f.Reason)) return f.Reason;
        if (string.IsNullOrWhiteSpace(f.SignalMetadataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(f.SignalMetadataJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "reason", "exit_reason", "exitReason", "why", "note" })
            {
                if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
                    return s.Length > 200 ? s[..200] : s;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}

/// <summary>
/// Sends the scripts the owner picked to the broker: every paper fill of a
/// routed script becomes a live order (or, in shadow, a logged would-be order),
/// worked by the owner's rules of 22 Dec 2026.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A limit at the touch: a BUY at the ask, a SELL at the bid.</item>
/// <item>Given 10 s to fill, then cancelled and tried again at a fresh price, three tries in all.
/// An entry that fills in part keeps what filled; an exit keeps selling the rest.</item>
/// <item>One order at a time per script; scripts run side by side.</item>
/// <item>When something is wrong (no sign-in, a stale feed, a refusal) no order is sent: a log line and an alert.</item>
/// <item>An order whose outcome is unknown is never sent again: the script stops until the owner clears it.</item>
/// <item>Exits follow the live ledger, not the switch: a script switched off with a position open still closes it.</item>
/// <item>No new entry after the 15:10 square-off, or while the kill switch is on. Exits always go.</item>
/// </list>
/// </remarks>
public sealed class LiveOrderRouter : ILiveOrderSink, IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILiveMarket _market;
    private readonly ILiveBrokerAccount _broker;
    private readonly ILiveVenues _venues;
    private readonly LiveTradeLog _log;
    private readonly IOptionsMonitor<LiveTradingOptions> _options;
    private readonly ILogger<LiveOrderRouter> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ConcurrentDictionary<string, Channel<LiveIntent>> _queues = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private int _pending;
    private int _disposed;

    public LiveOrderRouter(
        IServiceScopeFactory scopes,
        ILiveMarket market,
        ILiveBrokerAccount broker,
        ILiveVenues venues,
        LiveTradeLog log,
        IOptionsMonitor<LiveTradingOptions> options,
        TimeProvider time,
        ILogger<LiveOrderRouter> logger,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _scopes = scopes;
        _market = market;
        _broker = broker;
        _venues = venues;
        _log = log;
        _options = options;
        _logger = logger;
        _delay = delay ?? ((span, ct) => Task.Delay(span, time, ct));
    }

    /// <summary>Intents taken and not yet finished.</summary>
    public int Pending => Volatile.Read(ref _pending);

    public void Booked(LiveBookedFill fill)
    {
        try
        {
            Enqueue(LiveIntent.From(fill));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live router: a fill of run {RunId} could not be queued.", fill.RunId);
        }
    }

    /// <summary>Queues a close of one live position (the 15:10 square-off, the owner's "close all").</summary>
    public void Close(LivePosition position, string origin, string reason) =>
        Enqueue(new LiveIntent(position.UserId, position.StrategyName, position.RunId, string.Empty, position.Symbol, "SELL",
            0, null, ClosedPosition: true, origin, reason, null, position.Id));

    public void Enqueue(LiveIntent intent)
    {
        var queue = _queues.GetOrAdd(intent.Key, key =>
        {
            var channel = Channel.CreateUnbounded<LiveIntent>(new UnboundedChannelOptions { SingleReader = true });
            _ = Task.Run(() => WorkerAsync(channel.Reader, _stopping.Token));
            return channel;
        });

        Interlocked.Increment(ref _pending);
        if (!queue.Writer.TryWrite(intent)) Interlocked.Decrement(ref _pending);
    }

    /// <summary>Waits until every queued intent is finished (tests, and a clean shutdown).</summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (Pending > 0 && DateTime.UtcNow < until) await Task.Delay(10);
    }

    private async Task WorkerAsync(ChannelReader<LiveIntent> reader, CancellationToken stopping)
    {
        try
        {
            await foreach (var intent in reader.ReadAllAsync(stopping))
            {
                try
                {
                    await ProcessAsync(intent, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Live router: {Strategy} {Side} {Symbol} failed.", intent.StrategyName, intent.Side, intent.Symbol);
                    await FailedAsync(intent, ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ------------------------------------------------------------------ routing

    public async Task ProcessAsync(LiveIntent intent, CancellationToken cancellationToken)
    {
        bool buy = intent.Side == "BUY";
        if (buy && intent.Origin == "signal")
        {
            var route = await RouteAsync(intent.UserId, intent.StrategyName, cancellationToken);
            if (route is null || route.Mode == LiveRouteModes.Off) return;

            string mode = ModeName(route.Mode);
            if (intent.ClosedPosition)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Signal, LiveTradeSeverity.Warn,
                    $"{Script(intent)}: the paper BUY closed a short. The desk only buys options, so nothing goes to the broker."));
                return;
            }

            await OpenAsync(intent, route, _venues.For(mode), cancellationToken);
            return;
        }

        await CloseAsync(intent, cancellationToken);
    }

    private async Task OpenAsync(LiveIntent intent, LiveRoute route, ILiveVenue venue, CancellationToken cancellationToken)
    {
        string mode = venue.Mode;
        var now = _log.UtcNow;
        var quote = await _market.QuoteAsync(intent.Symbol, cancellationToken);
        decimal? index = await IndexAsync(intent.RunSymbol, cancellationToken);
        int lotSize = Math.Max(1, await _market.LotSizeAsync(intent.Symbol, cancellationToken));
        int lots = Math.Max(1, route.Lots);
        int units = lots * lotSize;

        await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Signal, LiveTradeSeverity.Info,
            $"{Script(intent)}: BUY {intent.Symbol}{Because(intent)}. Paper filled {intent.PaperLots} lot at {Rs(intent.PaperPrice)}; "
            + $"the broker gets {lots} lot ({units} units).", quote, index, lots: lots, quantity: units, price: intent.PaperPrice));

        string? problem = null;
        bool alert = false;
        if (route.HaltReason is { Length: > 0 } halt)
        {
            problem = $"This script is stopped: {halt}. New orders wait until it is cleared on Trade → Live.";
            alert = true;
        }
        else if (await _market.KillSwitchOnAsync(cancellationToken))
        {
            problem = "The kill switch is on: no new entry.";
        }
        else if (TimeOnly.FromDateTime(IstTime.ToIst(now)) >= _options.CurrentValue.SquareOff)
        {
            problem = $"After {_options.CurrentValue.SquareOffIst} IST no new entry is sent: every position closes then.";
        }
        else if (_market.WhyClosed(intent.Symbol, now) is { } closed)
        {
            problem = $"No order: {closed}.";
        }
        else if (StaleQuote(quote, now) is { } stale)
        {
            problem = $"No order: {stale}.";
            alert = true;
        }

        if (problem is not null)
        {
            await ProblemAsync(intent, mode, problem, alert, quote);
            return;
        }

        string? notReady = await _broker.WhyNotReadyAsync(cancellationToken);
        if (notReady is not null)
        {
            if (mode == UpstoxVenue.ModeName)
            {
                await ProblemAsync(intent, mode, $"No order: {notReady}", alert: true, quote);
                return;
            }

            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Problem, LiveTradeSeverity.Warn,
                $"In live this order would stop here: {notReady} Shadow goes on to show what would be sent.", quote));
        }

        decimal tick = await TickAsync(intent.Symbol, cancellationToken);

        if (mode == UpstoxVenue.ModeName && quote is not null && LivePricing.Limit("BUY", quote, tick) is { } first)
        {
            decimal? margin = null;
            try
            {
                margin = await _broker.AvailableMarginAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Problem, LiveTradeSeverity.Warn,
                    $"The margin could not be read ({ex.Message}); the order goes on and the broker checks it."));
            }

            decimal needed = first.Limit * units;
            if (margin is { } free && free < needed)
            {
                await ProblemAsync(intent, mode, $"No order: margin {Rs(free)} is less than the {Rs(needed)} the buy needs.", alert: true, quote);
                return;
            }
        }

        var result = await WorkAsync(intent, venue, "BUY", units, lotSize, tick, isExit: false, cancellationToken);
        if (result.Filled > 0)
        {
            await AddToLedgerAsync(intent, mode, lotSize, result, cancellationToken);
        }
    }

    private async Task CloseAsync(LiveIntent intent, CancellationToken cancellationToken)
    {
        var open = await OpenPositionsAsync(intent, cancellationToken);
        if (open.Count == 0)
        {
            if (intent.Origin != "signal") return;
            var route = await RouteAsync(intent.UserId, intent.StrategyName, cancellationToken);
            if (route is null || route.Mode == LiveRouteModes.Off) return;

            string mode = ModeName(route.Mode);
            int paperNow = await _market.PaperOpenLotsAsync(intent.RunId, intent.Symbol, cancellationToken);
            if (!intent.ClosedPosition && paperNow < 0)
            {
                await ProblemAsync(intent, mode,
                    $"{Script(intent)}: the paper SELL opened a short in {intent.Symbol}. The desk never sells options short, so nothing goes to the broker.",
                    alert: false, null);
                return;
            }

            var closedEarlier = await ClosedTodayAsync(intent, cancellationToken);
            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Signal, LiveTradeSeverity.Info,
                closedEarlier is { } done
                    ? $"{Script(intent)}: paper SELL {intent.Symbol}{Because(intent)} at {Rs(intent.PaperPrice)}. The live position was already closed "
                      + $"({done.ExitReason ?? "closed"}, at {Rs(done.ExitPrice)}), so nothing is sent."
                    : $"{Script(intent)}: paper SELL {intent.Symbol}{Because(intent)}. There is no live position to close (its entry was not sent or did not fill).",
                price: intent.PaperPrice));
            return;
        }

        foreach (var position in open)
        {
            int units = position.Quantity;
            if (intent.Origin == "signal" && !intent.ClosedPosition && intent.PaperLots > 0)
            {
                // A part close: sell the same share of the live position, in whole lots.
                int paperAfter = Math.Max(0, await _market.PaperOpenLotsAsync(intent.RunId, intent.Symbol, cancellationToken));
                int paperBefore = paperAfter + intent.PaperLots;
                int lotsHeld = position.Quantity / Math.Max(1, position.LotSize);
                int lotsToSell = paperBefore <= 0 ? lotsHeld : (int)Math.Floor((decimal)lotsHeld * intent.PaperLots / paperBefore);
                lotsToSell = Math.Clamp(lotsToSell, 1, lotsHeld);
                units = lotsToSell * position.LotSize;
            }

            await CloseOneAsync(intent, position, units, cancellationToken);
        }
    }

    private async Task CloseOneAsync(LiveIntent intent, LivePosition position, int units, CancellationToken cancellationToken)
    {
        var venue = _venues.For(position.Mode);
        string mode = venue.Mode;
        var now = _log.UtcNow;
        var quote = await _market.QuoteAsync(position.Symbol, cancellationToken);
        decimal? index = await IndexAsync(intent.RunSymbol, cancellationToken);
        int lots = units / Math.Max(1, position.LotSize);

        string what = intent.Origin switch
        {
            "square-off" => "square-off",
            "owner" => "the owner's close",
            _ => "paper SELL",
        };
        await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Signal, LiveTradeSeverity.Info,
            $"{Script(intent)}: {what} {position.Symbol}{Because(intent)}. The broker sells {lots} lot ({units} units)"
            + (intent.PaperPrice is { } p ? $"; paper filled at {Rs(p)}." : "."),
            quote, index, lots: lots, quantity: units, price: intent.PaperPrice, positionId: position.Id));

        string? problem = _market.WhyClosed(position.Symbol, now) is { } closed ? $"The exit cannot go: {closed}." : StaleQuote(quote, now) is { } stale ? $"The exit cannot go: {stale}." : null;
        if (problem is null && mode == UpstoxVenue.ModeName && await _broker.WhyNotReadyAsync(cancellationToken) is { } notReady)
            problem = $"The exit cannot go: {notReady}";

        if (problem is not null)
        {
            await ProblemAsync(intent, mode, problem + $" {units} units of {position.Symbol} are still held. Upstox squares an intraday position off near the close.", alert: true, quote, position.Id);
            return;
        }

        if (mode == ShadowVenue.ModeName && await _broker.WhyNotReadyAsync(cancellationToken) is { } shadowNotReady)
        {
            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Problem, LiveTradeSeverity.Warn,
                $"In live this exit would stop here: {shadowNotReady} Shadow goes on.", quote, positionId: position.Id));
        }

        decimal tick = await TickAsync(position.Symbol, cancellationToken);
        var result = await WorkAsync(intent, venue, "SELL", units, position.LotSize, tick, isExit: true, cancellationToken, position.Id);
        if (result.Filled > 0)
        {
            await ReduceLedgerAsync(intent, position.Id, result, cancellationToken);
        }
    }

    // ------------------------------------------------------------------ the loop

    /// <summary>What one order's tries came to.</summary>
    /// <param name="Filled">Units filled across the tries.</param>
    /// <param name="OrdersFilled">Orders that filled something: each pays brokerage.</param>
    public sealed record WorkResult(int Filled, decimal AveragePrice, int OrdersFilled, int Tries, bool Missed);

    private async Task<WorkResult> WorkAsync(
        LiveIntent intent, ILiveVenue venue, string side, int units, int lotSize, decimal tick, bool isExit,
        CancellationToken cancellationToken, long? positionId = null)
    {
        var options = _options.CurrentValue;
        string mode = venue.Mode;
        int attempts = Math.Max(1, options.Attempts);
        var wait = TimeSpan.FromSeconds(Math.Max(1, options.FillWaitSeconds));
        var poll = TimeSpan.FromSeconds(Math.Clamp(options.PollSeconds, 1, options.FillWaitSeconds));

        int remaining = units;
        int filled = 0;
        decimal value = 0m;
        int ordersFilled = 0;
        int tries = 0;
        bool exhausted = true;
        decimal? lastLimit = null;

        for (int attempt = 1; attempt <= attempts && remaining > 0; attempt++)
        {
            var now = _log.UtcNow;
            if (!isExit && await _market.KillSwitchOnAsync(cancellationToken))
            {
                await ProblemAsync(intent, mode, $"The kill switch came on: try {attempt} was not sent.", alert: false, null, positionId);
                exhausted = false;
                break;
            }

            var quote = await _market.QuoteAsync(intent.Symbol, cancellationToken);
            var priced = quote is null || StaleQuote(quote, now) is not null ? null : LivePricing.Limit(side, quote, tick);
            if (priced is null)
            {
                await ProblemAsync(intent, mode,
                    $"Try {attempt}: no price to send at ({StaleQuote(quote, now) ?? "the quote has no price"})."
                    + (isExit ? $" {remaining} units of {intent.Symbol} are still held." : string.Empty),
                    alert: true, quote, positionId);
                exhausted = false;
                break;
            }

            var (limit, from) = priced.Value;
            lastLimit = limit;
            int lots = remaining / Math.Max(1, lotSize);
            tries++;
            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Attempt, LiveTradeSeverity.Info,
                $"Try {attempt} of {attempts}: {side} {lots} lot ({remaining} units) at {Rs(limit)}, {from}.",
                quote, lots: lots, quantity: remaining, price: limit, attempt: attempt, positionId: positionId));

            VenueOrder order;
            try
            {
                order = await venue.PlaceAsync(intent.Symbol, side, lots, remaining, limit, cancellationToken);
            }
            catch (LiveOrderRefusedException ex)
            {
                string by = ex.ByDesk ? "the desk's rules" : "Upstox";
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Reject, LiveTradeSeverity.Error,
                    $"Refused by {by}: {ex.Message} It is not sent again." + (isExit ? $" {remaining} units are still held." : string.Empty),
                    quote, attempt: attempt, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: order refused", $"{side} {intent.Symbol}: {ex.Message}",
                    $"reject|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
                exhausted = false;
                break;
            }
            catch (LiveOrderUnknownException ex)
            {
                await HaltAsync(intent, mode, $"an order's outcome is unknown (tag {ex.Tag})", cancellationToken);
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Error, LiveTradeSeverity.Error,
                    $"No answer from the broker: {ex.Message} It is not sent again; this script is stopped until it is cleared.",
                    quote, attempt: attempt, tag: ex.Tag, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: order outcome unknown",
                    $"{side} {intent.Symbol}, tag {ex.Tag}. Check the order book at Upstox. The script is stopped.",
                    $"unknown|{intent.Key}", intent.Symbol, intent.RunId);
                exhausted = false;
                break;
            }

            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.OrderSent, LiveTradeSeverity.Info,
                mode == ShadowVenue.ModeName
                    ? $"Would send: {side} {remaining} units at {Rs(limit)} (not sent: shadow)."
                    : $"Sent: {side} {remaining} units at {Rs(limit)}" + (order.OrderIds.Count > 1 ? $" (Upstox split it in {order.OrderIds.Count})." : "."),
                quote, lots: lots, quantity: remaining, price: limit, attempt: attempt,
                orderId: string.Join(",", order.OrderIds), tag: order.Tag, positionId: positionId));

            VenueState state = new(0, null, false, false, "sent");
            var waited = TimeSpan.Zero;
            bool killed = false;
            while (waited < wait)
            {
                await _delay(poll, cancellationToken);
                waited += poll;
                try
                {
                    state = await venue.ReadAsync(order, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Problem, LiveTradeSeverity.Warn,
                        $"The order could not be read ({ex.Message}); trying again.", attempt: attempt, tag: order.Tag, positionId: positionId));
                }

                if (state.Final) break;

                // The kill switch cancels a resting entry at once, not when its wait is up.
                if (!isExit && await _market.KillSwitchOnAsync(cancellationToken))
                {
                    killed = true;
                    break;
                }
            }

            if (!state.Final)
            {
                state = await CancelledAsync(venue, order, state, cancellationToken);
                if (!state.Final)
                {
                    if (state.FilledQuantity > 0)
                    {
                        filled += state.FilledQuantity;
                        value += state.FilledQuantity * (state.AveragePrice ?? limit);
                        ordersFilled++;
                    }

                    await HaltAsync(intent, mode, $"a cancel could not be confirmed (tag {order.Tag})", cancellationToken);
                    await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Error, LiveTradeSeverity.Error,
                        $"The cancel could not be confirmed ({state.Status}); {state.FilledQuantity} of {remaining} units are known to have filled. "
                        + "Nothing more is sent; this script is stopped until it is cleared.",
                        attempt: attempt, tag: order.Tag, positionId: positionId));
                    await _log.AlertAsync(mode, error: true, $"{Script(intent)}: cancel not confirmed",
                        $"{side} {intent.Symbol}, tag {order.Tag}, status {state.Status}. The order may still be open: check the order book at Upstox. The script is stopped.",
                        $"cancel|{intent.Key}", intent.Symbol, intent.RunId);
                    exhausted = false;
                    break;
                }
            }

            int got = Math.Min(remaining, state.FilledQuantity);
            if (got > 0)
            {
                decimal price = state.AveragePrice ?? limit;
                filled += got;
                value += got * price;
                ordersFilled++;
                remaining -= got;
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Fill, LiveTradeSeverity.Info,
                    $"{(mode == ShadowVenue.ModeName ? "Would fill" : "Filled")}: {side} {got} units at {Rs(price)}"
                    + (state.Message is { Length: > 0 } m && mode == ShadowVenue.ModeName ? $" ({m})." : "."),
                    lots: got / Math.Max(1, lotSize), quantity: got, price: price, attempt: attempt, tag: order.Tag,
                    orderId: string.Join(",", order.OrderIds), positionId: positionId));
            }

            if (state.Rejected)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Reject, LiveTradeSeverity.Error,
                    $"Upstox rejected it: {state.Message ?? state.Status}. It is not sent again."
                    + (isExit && remaining > 0 ? $" {remaining} units are still held." : string.Empty),
                    attempt: attempt, tag: order.Tag, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: order rejected", $"{side} {intent.Symbol}: {state.Message ?? state.Status}",
                    $"reject|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
                exhausted = false;
                break;
            }

            if (remaining <= 0) break;

            if (killed)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Cancel, LiveTradeSeverity.Warn,
                    $"The kill switch came on: the entry order was cancelled at once"
                    + (got > 0 ? $"; {got} units had filled and are kept (the paper close sends their exit)." : "; nothing filled."),
                    attempt: attempt, tag: order.Tag, positionId: positionId));
                exhausted = false;
                break;
            }

            if (got > 0 && !isExit)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Cancel, LiveTradeSeverity.Warn,
                    $"Part filled: {got} units kept, the other {remaining} cancelled.", attempt: attempt, tag: order.Tag));
                remaining = 0;
                exhausted = false;
                break;
            }

            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Cancel, LiveTradeSeverity.Warn,
                got > 0
                    ? $"Part filled: {got} units sold; {remaining} left, tried again at a fresh price."
                    : $"Not filled in {wait.TotalSeconds:0} s at {Rs(limit)}: cancelled.",
                attempt: attempt, tag: order.Tag, positionId: positionId));
        }

        bool missed = remaining > 0 && exhausted && tries >= attempts;
        if (missed)
        {
            if (isExit)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Miss, LiveTradeSeverity.Error,
                    $"EXIT MISSED after {attempts} tries (last price {Rs(lastLimit)}): {remaining} units of {intent.Symbol} are still held.",
                    price: lastLimit, quantity: remaining, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: exit missed",
                    $"{remaining} units of {intent.Symbol} are still held after {attempts} tries. Close it at Upstox, or the 15:10 square-off tries again.",
                    $"miss|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
            }
            else
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Miss, LiveTradeSeverity.Warn,
                    $"Trade missed: not filled after {attempts} tries (last price {Rs(lastLimit)}). Cancelled; nothing is held.",
                    price: lastLimit, positionId: positionId));
            }
        }

        return new WorkResult(filled, filled > 0 ? Math.Round(value / filled, 4) : 0m, ordersFilled, tries, missed);
    }

    /// <summary>
    /// The order after its cancel. A cancel that fails is an order that may still
    /// be open, never an end to the work: it comes back as not final, with what
    /// was last known to have filled.
    /// </summary>
    private async Task<VenueState> CancelledAsync(ILiveVenue venue, VenueOrder order, VenueState last, CancellationToken cancellationToken)
    {
        VenueState state;
        try
        {
            state = await venue.CancelAsync(order, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Live router: the cancel of {Tag} failed.", order.Tag);
            return last with { Final = false, Status = $"{last.Status}, and the cancel failed: {ex.Message}" };
        }

        return !state.Final && state.FilledQuantity < last.FilledQuantity
            ? state with { FilledQuantity = last.FilledQuantity, AveragePrice = last.AveragePrice }
            : state;
    }

    /// <summary>
    /// Something no rule expected went wrong while an order was being worked, so
    /// what the broker holds is not known. Said aloud, and a live script takes no
    /// new order until the owner has looked. Each step stands alone: the same
    /// fault (a database that is down) may stop any of them.
    /// </summary>
    private async Task FailedAsync(LiveIntent intent, Exception failure)
    {
        // Live until the route says otherwise: when it cannot be read, the louder answer is the safe one.
        string mode = UpstoxVenue.ModeName;
        bool routed = true;
        try
        {
            var route = await RouteAsync(intent.UserId, intent.StrategyName, CancellationToken.None);
            routed = route is not null;
            if (route?.Mode == LiveRouteModes.Shadow) mode = ShadowVenue.ModeName;
            if (route?.Mode == LiveRouteModes.Live)
                await HaltAsync(intent, mode, $"the desk failed while working an order ({failure.GetType().Name})", CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live router: {Strategy} could not be stopped after a failure.", intent.StrategyName);
        }

        await _log.WriteAsync(Line(intent, routed ? mode : string.Empty, LiveTradeEventKinds.Error, LiveTradeSeverity.Error,
            $"The router failed on this {intent.Side}: {failure.GetType().Name}: {failure.Message}"));
        if (!routed) return;   // a script on paper only: nothing of it is at the broker
        await _log.AlertAsync(mode, error: true, $"{Script(intent)}: the desk failed on an order",
            $"{intent.Side} {intent.Symbol}: {failure.GetType().Name}. Check the positions and the order book at Upstox against Trade → Live.",
            $"failed|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
    }

    // ------------------------------------------------------------------ ledger

    private async Task AddToLedgerAsync(LiveIntent intent, string mode, int lotSize, WorkResult result, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var now = _log.UtcNow;
        var position = await db.LivePositions.FirstOrDefaultAsync(
            x => x.RunId == intent.RunId && x.Symbol == intent.Symbol && x.Mode == mode && x.Status == "Open", cancellationToken);

        if (position is null)
        {
            position = new LivePosition
            {
                Mode = mode,
                TradingDay = DateOnly.FromDateTime(IstTime.ToIst(now)),
                UserId = intent.UserId,
                RunId = intent.RunId,
                StrategyName = intent.StrategyName,
                Symbol = intent.Symbol,
                LotSize = lotSize,
                OpenedUtc = now,
            };
            db.LivePositions.Add(position);
        }

        decimal boughtValue = position.EntryPrice * position.BoughtQuantity + result.AveragePrice * result.Filled;
        decimal paperValue = (position.PaperEntryPrice ?? 0m) * position.BoughtQuantity + (intent.PaperPrice ?? result.AveragePrice) * result.Filled;
        position.BoughtQuantity += result.Filled;
        position.Quantity += result.Filled;
        position.EntryPrice = Math.Round(boughtValue / position.BoughtQuantity, 4);
        position.PaperEntryPrice = Math.Round(paperValue / position.BoughtQuantity, 4);
        position.Orders += result.OrdersFilled;
        position.UpdatedUtc = now;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReduceLedgerAsync(LiveIntent intent, long positionId, WorkResult result, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var position = await db.LivePositions.FirstAsync(x => x.Id == positionId, cancellationToken);
        var now = _log.UtcNow;

        int sold = Math.Min(result.Filled, position.Quantity);
        decimal soldValue = (position.ExitPrice ?? 0m) * position.SoldQuantity + result.AveragePrice * sold;
        decimal? paperExit = intent.PaperPrice;
        if (paperExit is { } pe)
        {
            decimal paperSoldValue = (position.PaperExitPrice ?? pe) * position.SoldQuantity + pe * sold;
            position.PaperExitPrice = Math.Round(paperSoldValue / (position.SoldQuantity + sold), 4);
        }

        position.SoldQuantity += sold;
        position.Quantity -= sold;
        position.ExitPrice = Math.Round(soldValue / position.SoldQuantity, 4);
        position.Orders += result.OrdersFilled;
        position.UpdatedUtc = now;

        if (position.Quantity <= 0)
        {
            position.Quantity = 0;
            position.Status = "Closed";
            position.ClosedUtc = now;
            position.ExitReason = Trim(intent.Origin == "signal" ? intent.Reason ?? intent.SignalType ?? "strategy exit" : intent.Reason ?? intent.Origin, 200);

            decimal buyTurnover = position.EntryPrice * position.BoughtQuantity;
            decimal sellTurnover = position.ExitPrice.Value * position.SoldQuantity;
            var charges = OptionCharges.For(buyTurnover, sellTurnover, position.Orders, ChargeSchedule.ForSymbol(position.Symbol));
            position.GrossPnl = Math.Round(sellTurnover - buyTurnover, 2);
            position.Charges = charges.Total;
            position.NetPnl = position.GrossPnl - charges.Total;

            decimal? paperGross = position.PaperExitPrice is { } px && position.PaperEntryPrice is { } pn
                ? Math.Round((px - pn) * position.SoldQuantity, 2)
                : null;
            decimal? slippage = paperGross is { } pg ? position.GrossPnl - pg : null;

            await db.SaveChangesAsync(CancellationToken.None);

            var data = JsonSerializer.Serialize(new
            {
                entry = position.EntryPrice,
                exit = position.ExitPrice,
                units = position.SoldQuantity,
                gross = position.GrossPnl,
                charges,
                net = position.NetPnl,
                paperEntry = position.PaperEntryPrice,
                paperExit = position.PaperExitPrice,
                paperGross,
                slippage,
                heldMinutes = Math.Round((now - position.OpenedUtc).TotalMinutes, 1),
                exitReason = position.ExitReason,
            });

            await _log.WriteAsync(Line(intent, position.Mode, LiveTradeEventKinds.TradeClosed,
                position.NetPnl < 0 ? LiveTradeSeverity.Warn : LiveTradeSeverity.Info,
                $"{Script(intent)}: trade closed in {position.Symbol}. Bought {position.SoldQuantity} at {Rs(position.EntryPrice)}, sold at {Rs(position.ExitPrice)}; "
                + $"net {Rs(position.NetPnl)} after charges of {Rs(charges.Total)}."
                + (paperGross is { } g ? $" Paper on the same units: {Rs(g)} gross; slippage {Rs(slippage)}." : string.Empty),
                price: position.ExitPrice, quantity: position.SoldQuantity, positionId: position.Id, pnl: position.NetPnl, data: data));
            return;
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<List<LivePosition>> OpenPositionsAsync(LiveIntent intent, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var query = db.LivePositions.AsNoTracking().Where(x => x.Status == "Open" && x.Quantity > 0);
        query = intent.PositionId is { } id
            ? query.Where(x => x.Id == id)
            : query.Where(x => x.RunId == intent.RunId && x.Symbol == intent.Symbol);
        return await query.OrderBy(x => x.Id).ToListAsync(cancellationToken);
    }

    private async Task<LivePosition?> ClosedTodayAsync(LiveIntent intent, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var today = _log.TodayIst;
        return await db.LivePositions.AsNoTracking()
            .Where(x => x.RunId == intent.RunId && x.Symbol == intent.Symbol && x.Status == "Closed" && x.TradingDay == today)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<LiveRoute?> RouteAsync(long userId, string strategy, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        return await db.LiveRoutes.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId && x.StrategyName == strategy, cancellationToken);
    }

    private async Task HaltAsync(LiveIntent intent, string mode, string reason, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var route = await db.LiveRoutes.FirstOrDefaultAsync(x => x.UserId == intent.UserId && x.StrategyName == intent.StrategyName, CancellationToken.None);
        if (route is null || route.HaltReason is not null) return;
        route.HaltReason = Trim($"{mode}: {reason}", 500);
        route.HaltedUtc = _log.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ProblemAsync(LiveIntent intent, string mode, string message, bool alert, LiveQuote? quote, long? positionId = null)
    {
        await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Problem, alert ? LiveTradeSeverity.Error : LiveTradeSeverity.Warn,
            message, quote, positionId: positionId));
        if (alert)
        {
            await _log.AlertAsync(mode, error: true, $"{Script(intent)}: {intent.Side} {intent.Symbol}", message,
                $"problem|{intent.Key}|{intent.Symbol}|{message.Split(':')[0]}", intent.Symbol, intent.RunId);
        }
    }

    private string? StaleQuote(LiveQuote? quote, DateTime now)
    {
        if (quote is null) return "there is no quote for the contract (is the feed subscribed to it?)";
        if (quote.Ltp is null && quote.Bid is null && quote.Ask is null) return "the quote has no price";
        double age = quote.AgeSeconds(now);
        int max = Math.Max(1, _options.CurrentValue.MaxQuoteAgeSeconds);
        return age > max ? $"the quote is {age:0} s old (the feed may have stopped)" : null;
    }

    private async Task<decimal> TickAsync(string symbol, CancellationToken cancellationToken)
    {
        decimal? tick = null;
        try
        {
            tick = await _broker.TickSizeAsync(symbol, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Tick size for {Symbol} not read.", symbol);
        }

        return tick is > 0 ? tick.Value : _options.CurrentValue.DefaultTickSize;
    }

    private async Task<decimal?> IndexAsync(string runSymbol, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runSymbol)) return null;
        var quote = await _market.QuoteAsync(runSymbol, cancellationToken);
        return quote?.Ltp;
    }

    private static string ModeName(string routeMode) =>
        routeMode == LiveRouteModes.Live ? UpstoxVenue.ModeName : ShadowVenue.ModeName;

    private static string Script(LiveIntent intent) =>
        Domain.Constants.StrategyNames.Display(intent.StrategyName);

    private static string Because(LiveIntent intent) =>
        string.IsNullOrWhiteSpace(intent.Reason) ? string.Empty : $" ({intent.Reason})";

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max];

    public static string Rs(decimal? value) =>
        value is null ? "—" : "₹" + value.Value.ToString("#,##0.00", CultureInfo.InvariantCulture);

    private static LiveTradeEvent Line(
        LiveIntent intent, string mode, string kind, string severity, string message,
        LiveQuote? quote = null, decimal? index = null, int? lots = null, int? quantity = null, decimal? price = null,
        int? attempt = null, string? orderId = null, string? tag = null, long? positionId = null, decimal? pnl = null, string? data = null) => new()
        {
            Mode = mode,
            Kind = kind,
            Severity = severity,
            UserId = intent.UserId,
            RunId = intent.RunId == 0 ? null : intent.RunId,
            StrategyName = intent.StrategyName,
            Symbol = intent.Symbol,
            Side = intent.Side,
            Lots = lots,
            Quantity = quantity,
            Price = price,
            Bid = quote?.Bid,
            Ask = quote?.Ask,
            Ltp = quote?.Ltp,
            IndexPrice = index,
            Attempt = attempt,
            OrderId = string.IsNullOrEmpty(orderId) ? null : orderId.Length > 64 ? orderId[..64] : orderId,
            Tag = tag,
            PositionId = positionId,
            Pnl = pnl,
            Message = message,
            DataJson = data,
        };

    /// <summary>Stops the workers. Safe twice: the container disposes it once as the router and once as the sink.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stopping.Cancel();
        _stopping.Dispose();
    }
}
