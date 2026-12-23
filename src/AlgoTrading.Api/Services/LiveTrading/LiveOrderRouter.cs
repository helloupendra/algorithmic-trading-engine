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
/// <param name="Origin">"signal", "square-off", "owner", "retry" (an exit asked for earlier and not finished), "sl" or "sl-off" (its SL order at the broker).</param>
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
/// <item>An exit is owed until the position is closed: when its tries fail it goes again, round after
/// round (<see cref="RetryExitsAsync"/>), and the script takes no new entry before that.</item>
/// <item>One order at a time per script; scripts run side by side.</item>
/// <item>When something is wrong (no sign-in, a stale feed, a refusal) no order is sent: a log line and an alert.</item>
/// <item>An order whose outcome is unknown is not sent again: the script stops until the owner clears it.
/// Only the 15:10 square-off and the owner's "close all" still go, once, after asking Upstox what is held.</item>
/// <item>Exits follow the live ledger, not the switch: a script switched off with a position open still closes it.</item>
/// <item>After an entry an SL order rests at the broker, far under it, for when the desk is down; every exit takes it off first.</item>
/// <item>No new entry after the 15:10 square-off, or while the kill switch is on. Exits always go.</item>
/// </list>
/// </remarks>
public sealed partial class LiveOrderRouter : ILiveOrderSink, IDisposable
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

    /// <summary>Intents taken and not finished, per script.</summary>
    private readonly ConcurrentDictionary<string, int> _busy = new(StringComparer.Ordinal);

    /// <summary>Exits asked for and not finished, by live position.</summary>
    private readonly ConcurrentDictionary<long, OwedExit> _exits = new();

    /// <summary>Scripts with an order out whose result is not in the ledger yet, and its contract.</summary>
    private readonly ConcurrentDictionary<string, string> _unsettled = new(StringComparer.Ordinal);

    /// <summary>Open positions whose paper leg was already closed at the last look.</summary>
    private readonly ConcurrentDictionary<long, byte> _paperFlat = new();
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

    /// <summary>Contracts with an order out whose result is not in the ledger yet: broker and desk may differ in them for a moment.</summary>
    public IReadOnlyCollection<string> ContractsAtWork() => _unsettled.Values.Concat(_slWork.Values).ToHashSet(StringComparer.Ordinal);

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
        _busy.AddOrUpdate(intent.Key, 1, (_, n) => n + 1);
        if (!queue.Writer.TryWrite(intent)) Finished(intent);
    }

    private void Finished(LiveIntent intent)
    {
        _busy.AddOrUpdate(intent.Key, 0, (_, n) => n - 1);
        Interlocked.Decrement(ref _pending);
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
                    Finished(intent);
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
        if (intent.Origin is SlOrigin or SlOffOrigin)
        {
            try
            {
                await WorkSlAsync(intent, cancellationToken);
            }
            finally
            {
                _slWork.TryRemove(intent.PositionId!.Value, out _);
            }

            return;
        }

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
        else if (await OwedExitOfAsync(intent, cancellationToken) is { } owed)
        {
            problem = $"No new entry: the exit of {owed} is not finished. The script goes on when that position is closed.";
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
        long? held = result.Filled > 0 ? await AddToLedgerAsync(intent, mode, lotSize, result, cancellationToken) : null;
        _unsettled.TryRemove(intent.Key, out _);
        if (held is { } positionId) await ProtectAsync(positionId, cancellationToken);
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
            // What is to be left of it: nothing, unless paper closed only a part.
            int keep = _exits.TryGetValue(position.Id, out var owed) && intent.Origin == "retry" ? owed.Keep : 0;
            if (intent.Origin == "signal" && !intent.ClosedPosition && intent.PaperLots > 0)
            {
                // A part close: sell the same share of the live position, in whole lots.
                // An earlier part still being sold is counted as gone already.
                int paperAfter = Math.Max(0, await _market.PaperOpenLotsAsync(intent.RunId, intent.Symbol, cancellationToken));
                int paperBefore = paperAfter + intent.PaperLots;
                int lotsHeld = Math.Min(position.Quantity, owed?.Keep ?? position.Quantity) / Math.Max(1, position.LotSize);
                int lotsToSell = paperBefore <= 0 ? lotsHeld : (int)Math.Floor((decimal)lotsHeld * intent.PaperLots / paperBefore);
                lotsToSell = Math.Clamp(lotsToSell, Math.Min(1, lotsHeld), lotsHeld);
                keep = (lotsHeld - lotsToSell) * position.LotSize;
            }

            await CloseOneAsync(intent, position, keep, cancellationToken);
        }
    }

    private async Task CloseOneAsync(LiveIntent intent, LivePosition position, int keep, CancellationToken cancellationToken)
    {
        try
        {
            await CloseOneWithSlAsync(intent, position, keep, cancellationToken);
        }
        finally
        {
            _slWork.TryRemove(position.Id, out _);
        }
    }

    private async Task CloseOneWithSlAsync(LiveIntent intent, LivePosition position, int keep, CancellationToken cancellationToken)
    {
        var venue = _venues.For(position.Mode);
        string mode = venue.Mode;
        var now = _log.UtcNow;
        var exit = _exits.GetOrAdd(position.Id, _ => new OwedExit(intent, mode, keep));
        if (keep < exit.Keep) (exit.Intent, exit.Keep) = (intent, keep);
        int units = position.Quantity - exit.Keep;
        if (units <= 0)
        {
            _exits.TryRemove(position.Id, out _);
            return;
        }

        bool again = exit.Rounds > 0 || intent.Origin == "retry";
        if (exit.Keep == 0) await MarkExitAskedAsync(intent, position, cancellationToken);
        var quote = await _market.QuoteAsync(position.Symbol, cancellationToken);
        decimal? index = await IndexAsync(intent.RunSymbol, cancellationToken);
        int lots = units / Math.Max(1, position.LotSize);

        string what = intent.Origin switch
        {
            "square-off" => "square-off",
            "owner" => "the owner's close",
            _ => "paper SELL",
        };
        if (intent.Origin != "retry")
        {
            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Signal, LiveTradeSeverity.Info,
                $"{Script(intent)}: {what} {position.Symbol}{Because(intent)}. The broker sells {lots} lot ({units} units)"
                + (intent.PaperPrice is { } p ? $"; paper filled at {Rs(p)}." : "."),
                quote, index, lots: lots, quantity: units, price: intent.PaperPrice, positionId: position.Id));
        }

        string? problem = _market.WhyClosed(position.Symbol, now) is { } closed ? $"The exit cannot go: {closed}." : null;
        if (problem is null && mode == UpstoxVenue.ModeName && await _broker.WhyNotReadyAsync(cancellationToken) is { } notReady)
            problem = $"The exit cannot go: {notReady}";

        // Paper asks for more of a contract whose last sell may still be out: owed, and it waits for the owner like that one.
        if (problem is null && mode == UpstoxVenue.ModeName && again && intent.Origin is "signal" or "retry"
            && SellInDoubt((await RouteAsync(intent.UserId, intent.StrategyName, cancellationToken))?.HaltReason, position.Symbol))
            problem = "The exit waits: what became of the last sell is not known. Check Upstox, then clear the stop on Trade → Live.";

        // Its SL order may have sold it already: booked before the account is asked what is left.
        if (problem is null && again && position.SlTag is not null && !SlExpired(position))
        {
            if (await ReadSlAsync(position, cancellationToken) is { Final: true } sl)
            {
                _slWork[position.Id] = position.Symbol;
                await BookSlAsync(position, sl, cancellationToken);
                if (await LeftAfterSlAsync(position.Id, exit, cancellationToken) is not { } left) return;
                position = left;
                units = position.Quantity - exit.Keep;
            }
        }

        // An exit that did not finish was alerted, so the owner may have closed it at Upstox by hand since.
        // Looked at before the quote: a stopped feed is a likely reason to close it by hand.
        if (problem is null && mode == UpstoxVenue.ModeName && again)
        {
            decimal? share = await ShareAtBrokerAsync(position, cancellationToken);
            if (share is null)
            {
                problem = "The exit waits: Upstox did not say what the account holds, and nothing is sold blind.";
            }
            else if (share <= 0)
            {
                problem = "The exit waits: Upstox shows none of it left for this script.";
                if (++exit.Gone >= GoneLooks)
                {
                    await HaltAsync(intent, mode, InDoubt("Upstox no longer shows a position the desk still has open", intent, "closed outside the desk?"), cancellationToken);
                    await ProblemAsync(intent, mode,
                        $"Upstox shows none of {position.Symbol} left, but the desk still has {units} units open. Was it closed at Upstox by hand? "
                        + "Check there, then press \"Clear the stop\" on Trade → Live: the desk looks once more and closes its own record. Nothing more is sent until then.",
                        alert: true, quote, position.Id);
                    exit.Gone = 0;
                    exit.Wait(now, BlockedGap);
                    return;
                }
            }
            else
            {
                exit.Gone = 0;
                int sellable = (int)Math.Floor(share.Value / Math.Max(1, position.LotSize)) * position.LotSize;
                if (sellable > 0 && sellable < units) units = sellable;
            }
        }

        if (problem is null && StaleQuote(quote, now) is { } stale) problem = $"The exit cannot go: {stale}.";
        if (problem is not null)
        {
            exit.Wait(now, BlockedGap);
            if (exit.Says(problem, now))
            {
                await ProblemAsync(intent, mode, problem + $" {units} units of {position.Symbol} are still held. The desk tries again until it is closed; "
                    + "this script takes no new entry before that.", alert: true, quote, position.Id);
            }

            return;
        }

        // Never two sells for the same units: the SL order goes first, and only once that is certain is anything sold.
        if (position.SlTag is not null)
        {
            if (!await TakeOffSlAsync(position, cancellationToken))
            {
                exit.Wait(now, BlockedGap);
                const string waits = "The exit waits: the SL order at Upstox could not be cancelled for certain, and a sell beside it could open a short.";
                if (exit.Says(waits, now))
                {
                    await ProblemAsync(intent, mode, waits + $" {units} units of {position.Symbol} are still held, with the SL order under them. The desk tries again until it is closed.",
                        alert: true, quote, position.Id);
                }

                return;
            }

            if (await LeftAfterSlAsync(position.Id, exit, cancellationToken) is not { } left) return;
            position = left;
            units = Math.Min(units, position.Quantity - exit.Keep);
        }

        if (again)
        {
            await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Exit, LiveTradeSeverity.Warn,
                $"{Script(intent)}: exit of {position.Symbol} tried again (round {exit.Rounds + 1}){Because(intent)}: {units} units.",
                quote, lots: units / Math.Max(1, position.LotSize), quantity: units, positionId: position.Id));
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

        _unsettled.TryRemove(intent.Key, out _);

        if (position.Quantity - result.Filled <= exit.Keep)
        {
            _exits.TryRemove(position.Id, out _);
            if (again)
            {
                await _log.AlertAsync(mode, error: false, $"{Script(intent)}: exit done",
                    $"{position.Symbol} is sold after {exit.Rounds + 1} rounds, the last at {Rs(result.AveragePrice)}.",
                    $"exit-done|{intent.Key}|{position.Id}", position.Symbol, position.RunId);
            }

            if (exit.Keep > 0) await ProtectAsync(position.Id, cancellationToken);
            return;
        }

        exit.Rounds++;
        exit.Wait(_log.UtcNow, result.End switch
        {
            WorkEnd.Refused => RefusedGap,
            WorkEnd.NoPrice => BlockedGap,
            _ => TimeSpan.Zero,      // not filled: the price moved, so the next round goes at once
        });

        // It waits now, so it is covered again meanwhile.
        if (result.End is WorkEnd.Refused or WorkEnd.NoPrice) await ProtectAsync(position.Id, cancellationToken);
    }

    /// <summary>The position after its SL order was booked, or null when nothing is left to sell; its exit is then done.</summary>
    private async Task<LivePosition?> LeftAfterSlAsync(long positionId, OwedExit exit, CancellationToken cancellationToken)
    {
        if (await OpenPositionAsync(positionId, cancellationToken) is { } left && left.Quantity > exit.Keep) return left;
        _exits.TryRemove(positionId, out _);
        return null;
    }

    // ------------------------------------------------------------------ exits until closed

    /// <summary>Between two rounds of an exit that could not be sent (no quote, no sign-in).</summary>
    private static readonly TimeSpan BlockedGap = TimeSpan.FromSeconds(10);

    /// <summary>Between two rounds of an exit that was refused.</summary>
    private static readonly TimeSpan RefusedGap = TimeSpan.FromSeconds(30);

    /// <summary>An exit that waits for the same reason says so this often.</summary>
    private static readonly TimeSpan SayAgainAfter = TimeSpan.FromMinutes(5);

    /// <summary>Looks in a row that must show nothing left at Upstox before the desk believes it.</summary>
    private const int GoneLooks = 3;

    /// <summary>An exit asked for and not finished. Touched by its script's worker only, and by the clock while that is idle.</summary>
    private sealed class OwedExit(LiveIntent intent, string mode, int keep)
    {
        private string? _said;
        private DateTime _saidUtc;

        public LiveIntent Intent { get; set; } = intent;

        public string Mode { get; } = mode;

        /// <summary>Units to be left: more than zero only when paper closed a part.</summary>
        public int Keep { get; set; } = keep;

        /// <summary>Rounds that ended with units still held.</summary>
        public int Rounds { get; set; }

        /// <summary>Looks in a row that showed nothing left at the broker.</summary>
        public int Gone { get; set; }

        public DateTime NextUtc { get; private set; }

        public void Wait(DateTime now, TimeSpan gap) => NextUtc = now + gap;

        /// <summary>Whether this reason is to be said now: it is new (numbers aside), or was last said a while ago.</summary>
        public bool Says(string problem, DateTime now)
        {
            string text = new(problem.Where(c => !char.IsDigit(c)).ToArray());
            if (text == _said && now - _saidUtc < SayAgainAfter) return false;
            (_said, _saidUtc) = (text, now);
            return true;
        }
    }

    /// <summary>
    /// Queues another round for every exit that is owed: asked for and not
    /// finished, a position paper has left, or any position after the
    /// square-off time or while the kill switch is on. Read from the ledger, so
    /// a restart loses none of them.
    /// Returns how many are owed; the clock looks more often while there are any.
    /// </summary>
    /// <param name="live">False while live positions must wait (a restart's leftover orders are not cancelled yet).</param>
    public async Task<int> RetryExitsAsync(bool live, CancellationToken cancellationToken)
    {
        var now = _log.UtcNow;
        var today = _log.TodayIst;
        bool afterSquareOff = TimeOnly.FromDateTime(IstTime.ToIst(now)) >= _options.CurrentValue.SquareOff;

        List<LivePosition> open;
        List<LiveRoute> halted;
        await using (var scope = _scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            // A shadow position left from an earlier day holds nothing at the broker: the 15:10 square-off looks at it.
            open = await db.LivePositions.AsNoTracking()
                .Where(x => x.Status == "Open" && x.Quantity > 0 && (x.Mode == UpstoxVenue.ModeName || x.TradingDay == today))
                .OrderBy(x => x.Id).ToListAsync(cancellationToken);
            halted = await db.LiveRoutes.AsNoTracking().Where(x => x.HaltReason != null).ToListAsync(cancellationToken);
        }

        bool killed = false;
        try
        {
            killed = open.Count > 0 && await _market.KillSwitchOnAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Not known is not "on": nothing is sold for it, and the exits owed for another reason still go.
            _logger.LogWarning(ex, "The kill switch could not be read; looking again at the next pass.");
        }

        int owed = 0;
        foreach (var position in open)
        {
            string key = $"{position.UserId}|{position.StrategyName}";
            bool known = _exits.TryGetValue(position.Id, out var exit);
            if (_busy.GetValueOrDefault(key) > 0)
            {
                if (known || killed || position.ExitReason is not null) owed++;
                continue;                                        // its script is at work: look again next time
            }

            if (_market.WhyClosed(position.Symbol, now) is not null) continue;

            string? why = known || position.ExitReason is not null ? exit?.Intent.Reason ?? position.ExitReason
                : killed ? "kill switch"
                : afterSquareOff ? $"square-off at {_options.CurrentValue.SquareOffIst} IST"
                : null;
            if (!known && why is null)
            {
                // Paper is out and the broker is not: the exit was lost (a restart, a failure). Believed at the second look.
                if (await _market.PaperOpenLotsAsync(position.RunId, position.Symbol, cancellationToken) > 0)
                {
                    _paperFlat.TryRemove(position.Id, out _);
                    continue;
                }

                if (_paperFlat.TryAdd(position.Id, 0)) continue;
                why = "paper is out of it";
            }

            owed++;
            if (exit is not null && now < exit.NextUtc) continue;
            if (position.Mode == UpstoxVenue.ModeName
                && (!live || halted.Any(r => r.UserId == position.UserId && r.StrategyName == position.StrategyName && SellInDoubt(r.HaltReason, position.Symbol))))
                continue;                                        // an order may still be out: the owner looks first

            Enqueue((exit?.Intent ?? new LiveIntent(position.UserId, position.StrategyName, position.RunId, string.Empty, position.Symbol, "SELL",
                    0, null, ClosedPosition: true, "retry", why, null))
                with { PositionId = position.Id, Origin = "retry", PaperLots = 0, ClosedPosition = true });
        }

        var ids = open.Select(x => x.Id).ToHashSet();
        foreach (long id in _exits.Keys.Where(id => !ids.Contains(id))) _exits.TryRemove(id, out _);
        foreach (long id in _paperFlat.Keys.Where(id => !ids.Contains(id))) _paperFlat.TryRemove(id, out _);
        return owed;
    }

    /// <summary>
    /// Notes on a run's open live positions that their exit is asked for; the
    /// clock's next look sends it. Not sent from here, so the rules for a sell
    /// in doubt and for a restart's leftover orders hold. Returns how many.
    /// </summary>
    public async Task<int> AskExitsAsync(long runId, string reason)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var open = await db.LivePositions.Where(x => x.RunId == runId && x.Status == "Open" && x.Quantity > 0).ToListAsync(CancellationToken.None);
        foreach (var position in open) position.ExitReason ??= Trim(reason, 200);
        await db.SaveChangesAsync(CancellationToken.None);
        return open.Count;
    }

    /// <summary>
    /// The owner cleared a script's stop. A position whose exit was asked for
    /// and that Upstox no longer shows is closed in the desk's record; its
    /// price is not known here, so it has no P&amp;L. Returns the contracts.
    /// </summary>
    public async Task<IReadOnlyList<string>> CloseGoneAsync(long userId, string strategy, CancellationToken cancellationToken)
    {
        var closed = new List<string>();
        if (_busy.GetValueOrDefault($"{userId}|{strategy}") > 0) return closed;

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var asked = await db.LivePositions
            .Where(x => x.UserId == userId && x.StrategyName == strategy && x.Mode == UpstoxVenue.ModeName && x.Status == "Open" && x.ExitReason != null)
            .ToListAsync(cancellationToken);
        foreach (var position in asked)
        {
            decimal? share = await ShareAtBrokerAsync(position, cancellationToken);
            if (share is null or > 0) continue;

            // Its SL order must not stay behind: with nothing held it would open a short.
            if (position.SlTag is not null)
            {
                try
                {
                    if (!await TakeOffSlAsync(position, cancellationToken)) continue;
                }
                finally
                {
                    _slWork.TryRemove(position.Id, out _);
                }

                await db.Entry(position).ReloadAsync(cancellationToken);
                if (position.Status != "Open") continue;         // the SL order had sold it, and is booked
            }

            position.Status = "Closed";
            position.Quantity = 0;
            position.ClosedUtc = position.UpdatedUtc = _log.UtcNow;
            position.ExitReason = "closed at Upstox, not by the desk";
            _exits.TryRemove(position.Id, out _);
            closed.Add(position.Symbol);
        }

        if (closed.Count > 0) await db.SaveChangesAsync(CancellationToken.None);
        return closed;
    }

    /// <summary>
    /// What Upstox holds of a contract for this position: the account's net,
    /// less what the desk's other positions in it still need. Among positions
    /// that are all being closed the older ones come first, so two scripts
    /// never sell the same lot. Null when Upstox did not say. A contract of an
    /// earlier day that Upstox no longer lists has expired: none is held.
    /// </summary>
    private async Task<decimal?> ShareAtBrokerAsync(LivePosition position, CancellationToken cancellationToken)
    {
        decimal others;
        await using (var scope = _scopes.CreateAsyncScope())
        {
            // The ledger first, then the broker: a sale landing in between makes the share smaller, never larger.
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            others = await db.LivePositions.AsNoTracking()
                .Where(x => x.Symbol == position.Symbol && x.Mode == position.Mode && x.Status == "Open" && x.Id != position.Id
                            && (x.Id < position.Id || x.ExitReason == null))
                .SumAsync(x => x.Quantity, cancellationToken);
        }

        try
        {
            var net = await _broker.NetPositionsAsync([position.Symbol], cancellationToken);
            if (net.TryGetValue(position.Symbol, out decimal held)) return held - others;
            return position.TradingDay < _log.TodayIst ? 0m : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Live router: what Upstox holds of {Symbol} was not read.", position.Symbol);
            return null;
        }
    }

    /// <summary>The contract of this script whose exit is not finished, or null.</summary>
    private async Task<string?> OwedExitOfAsync(LiveIntent intent, CancellationToken cancellationToken)
    {
        if (_exits.Values.FirstOrDefault(x => x.Intent.Key == intent.Key) is { } exit) return exit.Intent.Symbol;

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var today = _log.TodayIst;
        return await db.LivePositions.AsNoTracking()
            .Where(x => x.UserId == intent.UserId && x.StrategyName == intent.StrategyName && x.Status == "Open" && x.Quantity > 0
                        && x.ExitReason != null && (x.Mode == UpstoxVenue.ModeName || x.TradingDay == today))
            .Select(x => x.Symbol)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Writes on the open position that its exit was asked for, and why, so a restart still knows it. Never holds the exit up.</summary>
    private async Task MarkExitAskedAsync(LiveIntent intent, LivePosition position, CancellationToken cancellationToken)
    {
        if (position.ExitReason is not null) return;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var row = await db.LivePositions.FirstAsync(x => x.Id == position.Id, cancellationToken);
            row.ExitReason = ExitReasonOf(intent);
            row.PaperExitPrice ??= intent.PaperPrice;
            row.UpdatedUtc = _log.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Live router: the exit asked for position {Id} could not be noted; it goes on.", position.Id);
        }
    }

    private static string ExitReasonOf(LiveIntent intent) =>
        Trim(intent.Origin == "signal" ? intent.Reason ?? intent.SignalType ?? "strategy exit" : intent.Reason ?? intent.Origin, 200);

    /// <summary>A stop's reason that names the order it is about; <see cref="SellInDoubt"/> reads it back, also after a restart.</summary>
    private static string InDoubt(string what, LiveIntent intent, string detail) => $"{what} ({intent.Side} {intent.Symbol}, {detail})";

    /// <summary>Whether a sell of this contract may still be out at the broker: it is not sent again until the owner clears the stop.</summary>
    private static bool SellInDoubt(string? haltReason, string symbol) =>
        haltReason?.Contains($"(SELL {symbol},", StringComparison.Ordinal) == true;

    // ------------------------------------------------------------------ the loop

    /// <summary>Why the tries ended.</summary>
    public enum WorkEnd
    {
        Done,
        Missed,
        NoPrice,
        Refused,

        /// <summary>What became of the last order is not known.</summary>
        InDoubt,
    }

    /// <summary>What one order's tries came to.</summary>
    /// <param name="Filled">Units filled across the tries.</param>
    /// <param name="OrdersFilled">Orders that filled something: each pays brokerage.</param>
    public sealed record WorkResult(int Filled, decimal AveragePrice, int OrdersFilled, int Tries, WorkEnd End);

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
        var end = WorkEnd.Done;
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
                end = WorkEnd.NoPrice;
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
            _unsettled[intent.Key] = intent.Symbol;
            try
            {
                order = await venue.PlaceAsync(intent.Symbol, side, lots, remaining, limit, cancellationToken);
            }
            catch (LiveOrderRefusedException ex)
            {
                string by = ex.ByDesk ? "the desk's rules" : "Upstox";
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Reject, LiveTradeSeverity.Error,
                    $"Refused by {by}: {ex.Message} " + (isExit ? $"{remaining} units are still held; the desk tries again." : "It is not sent again."),
                    quote, attempt: attempt, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: order refused", $"{side} {intent.Symbol}: {ex.Message}",
                    $"reject|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
                exhausted = false;
                end = WorkEnd.Refused;
                break;
            }
            catch (LiveOrderUnknownException ex)
            {
                await HaltAsync(intent, mode, InDoubt("an order's outcome is unknown", intent, $"tag {ex.Tag}"), cancellationToken);
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Error, LiveTradeSeverity.Error,
                    $"No answer from the broker: {ex.Message} It is not sent again; this script is stopped until it is cleared.",
                    quote, attempt: attempt, tag: ex.Tag, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: order outcome unknown",
                    $"{side} {intent.Symbol}, tag {ex.Tag}. Check the order book at Upstox. The script is stopped.",
                    $"unknown|{intent.Key}", intent.Symbol, intent.RunId);
                exhausted = false;
                end = WorkEnd.InDoubt;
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

                    await HaltAsync(intent, mode, InDoubt("a cancel could not be confirmed", intent, $"tag {order.Tag}"), cancellationToken);
                    await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Error, LiveTradeSeverity.Error,
                        $"The cancel could not be confirmed ({state.Status}); {state.FilledQuantity} of {remaining} units are known to have filled. "
                        + "Nothing more is sent; this script is stopped until it is cleared.",
                        attempt: attempt, tag: order.Tag, positionId: positionId));
                    await _log.AlertAsync(mode, error: true, $"{Script(intent)}: cancel not confirmed",
                        $"{side} {intent.Symbol}, tag {order.Tag}, status {state.Status}. The order may still be open: check the order book at Upstox. The script is stopped.",
                        $"cancel|{intent.Key}", intent.Symbol, intent.RunId);
                    exhausted = false;
                    end = WorkEnd.InDoubt;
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
                    $"Upstox rejected it: {state.Message ?? state.Status}. "
                    + (isExit ? $"{remaining} units are still held; the desk tries again." : "It is not sent again."),
                    attempt: attempt, tag: order.Tag, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: order rejected", $"{side} {intent.Symbol}: {state.Message ?? state.Status}",
                    $"reject|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
                exhausted = false;
                end = WorkEnd.Refused;
                break;
            }

            if (remaining <= 0) break;
            if (filled == 0) _unsettled.TryRemove(intent.Key, out _);     // cancelled with nothing filled: nothing is out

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
            end = WorkEnd.Missed;
            if (isExit)
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Miss, LiveTradeSeverity.Error,
                    $"EXIT MISSED after {attempts} tries (last price {Rs(lastLimit)}): {remaining} units of {intent.Symbol} are still held. The desk tries again until it is closed.",
                    price: lastLimit, quantity: remaining, positionId: positionId));
                await _log.AlertAsync(mode, error: true, $"{Script(intent)}: exit missed",
                    $"{remaining} units of {intent.Symbol} are still held after {attempts} tries. The desk goes on trying at a fresh price until it is closed, and this script takes no new entry before that.",
                    $"miss|{intent.Key}|{intent.Symbol}", intent.Symbol, intent.RunId);
            }
            else
            {
                await _log.WriteAsync(Line(intent, mode, LiveTradeEventKinds.Miss, LiveTradeSeverity.Warn,
                    $"Trade missed: not filled after {attempts} tries (last price {Rs(lastLimit)}). Cancelled; nothing is held.",
                    price: lastLimit, positionId: positionId));
            }
        }

        return new WorkResult(filled, filled > 0 ? Math.Round(value / filled, 4) : 0m, ordersFilled, tries, end);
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
    /// new order until the owner has looked. An exit with no order out is only
    /// said: it is still owed, and goes again. Each step stands alone: the same
    /// fault (a database that is down) may stop any of them.
    /// </summary>
    private async Task FailedAsync(LiveIntent intent, Exception failure)
    {
        // Live until the route says otherwise: when it cannot be read, the louder answer is the safe one.
        string mode = UpstoxVenue.ModeName;
        bool routed = true;
        bool sell = intent.Side == "SELL";
        bool orderOut = _unsettled.TryRemove(intent.Key, out _);
        var exits = _exits.Values.Where(x => x.Intent.Key == intent.Key && x.Intent.Symbol == intent.Symbol).ToList();
        bool holdsLive = exits.Any(x => x.Mode == UpstoxVenue.ModeName);
        foreach (var exit in exits) exit.Wait(_log.UtcNow, RefusedGap);
        try
        {
            var route = await RouteAsync(intent.UserId, intent.StrategyName, CancellationToken.None);
            routed = route is not null;
            if (route?.Mode == LiveRouteModes.Shadow && !holdsLive) mode = ShadowVenue.ModeName;
            if ((route?.Mode == LiveRouteModes.Live || holdsLive) && (orderOut || !sell))
                await HaltAsync(intent, mode, InDoubt("the desk failed while working an order", intent, failure.GetType().Name), CancellationToken.None);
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

    /// <summary>Returns the position's id.</summary>
    private async Task<long> AddToLedgerAsync(LiveIntent intent, string mode, int lotSize, WorkResult result, CancellationToken cancellationToken)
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
        return position.Id;
    }

    /// <param name="slTag">The units were sold by this SL order: it is taken out of the ledger in the same save, and only once.</param>
    private async Task ReduceLedgerAsync(LiveIntent intent, long positionId, WorkResult result, CancellationToken cancellationToken, string? slTag = null)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var position = await db.LivePositions.FirstAsync(x => x.Id == positionId, cancellationToken);
        var now = _log.UtcNow;
        if (slTag is not null)
        {
            if (position.SlTag != slTag) return;                 // booked already ("Clear the stop" does not wait for the script's queue)
            ClearSl(position);
        }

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
            position.ExitReason ??= ExitReasonOf(intent);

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

    private Task HaltAsync(LiveIntent intent, string mode, string reason, CancellationToken cancellationToken) =>
        HaltAsync(intent.UserId, intent.StrategyName, mode, reason);

    /// <summary>Stops a script's new orders until the owner clears it.</summary>
    public async Task HaltAsync(long userId, string strategy, string mode, string reason)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var route = await db.LiveRoutes.FirstOrDefaultAsync(x => x.UserId == userId && x.StrategyName == strategy, CancellationToken.None);
        if (route is null || route.HaltReason?.Contains(reason, StringComparison.Ordinal) == true) return;
        // The newest first, but a sell in doubt before all: it must stay readable here when the text is cut.
        string text = $"{mode}: {reason}";
        route.HaltReason = Trim(route.HaltReason is not { } before ? text
            : before.Contains("(SELL ", StringComparison.Ordinal) && !reason.Contains("(SELL ", StringComparison.Ordinal) ? $"{before}; {text}"
            : $"{text}; {before}", 500);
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
