using System.Collections.Concurrent;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>
/// The SL order at the broker: a stop-loss limit SELL placed right after an
/// entry, far under it, so a position is not left without a stop when the
/// desk, its server or its line is down. The script's own exits stay the
/// normal way out.
/// </summary>
/// <remarks>
/// It is a second SELL for the same units, so three rules keep it from ever
/// selling them twice:
/// <list type="bullet">
/// <item>It is worked by the script's own queue, never beside another order of the script.</item>
/// <item>No SELL of the desk goes before the SL order is confirmed cancelled; what it sold meanwhile is taken off first.</item>
/// <item>Its tag is in the ledger before it is sent, so a restart finds it, keeps it and cancels it like any other.</item>
/// </list>
/// Behind them <c>UpstoxOrderClient</c> refuses a SELL for units an open SELL already covers.
/// </remarks>
public sealed partial class LiveOrderRouter
{
    private const string SlOrigin = "sl";

    /// <summary>Takes the SL order off: Upstox holds fewer units than it would sell.</summary>
    private const string SlOffOrigin = "sl-off";

    /// <summary>Quick tries of one placement: Upstox can show a fill in the positions a moment late.</summary>
    private const int SlTries = 3;

    /// <summary>Rounds of placing for one position; then the owner has been told often enough.</summary>
    private const int SlRounds = 5;

    /// <summary>A sent SL order that Upstox does not know after this was never taken.</summary>
    private static readonly TimeSpan SlLostAfter = TimeSpan.FromMinutes(1);

    /// <summary>Positions whose SL order could not be placed, and when it is tried again.</summary>
    private readonly ConcurrentDictionary<long, (int Rounds, DateTime NextUtc)> _slWaits = new();

    /// <summary>Positions whose SL order is being worked, and their contract: broker and desk may differ in it for a moment.</summary>
    private readonly ConcurrentDictionary<long, string> _slWork = new();

    /// <summary>Contracts of which Upstox held less than their SL orders would sell, at the last look.</summary>
    private readonly ConcurrentDictionary<string, byte> _heldLess = new(StringComparer.Ordinal);

    // ------------------------------------------------------------------ the look

    /// <summary>
    /// Looks at the SL order of every open position: one that is missing is
    /// placed, one that sold is booked, one that was triggered and did not fill
    /// is taken over, and one Upstox holds too little for is cancelled. Only
    /// reads here; the script's own queue does the work.
    /// </summary>
    /// <param name="live">False while live positions must wait (a restart's leftover orders are not cancelled yet).</param>
    public async Task WatchSlAsync(bool live, CancellationToken cancellationToken)
    {
        try
        {
            var today = _log.TodayIst;
            List<LivePosition> open;
            await using (var scope = _scopes.CreateAsyncScope())
            {
                open = await scope.ServiceProvider.GetRequiredService<TradingDbContext>().LivePositions.AsNoTracking()
                    .Where(x => x.Status == "Open" && x.Quantity > 0 && ((x.Mode == UpstoxVenue.ModeName && live) || (x.Mode != UpstoxVenue.ModeName && x.TradingDay == today)))
                    .OrderBy(x => x.Id).ToListAsync(cancellationToken);
            }

            foreach (long id in _slWaits.Keys.Where(id => open.All(x => x.Id != id))) _slWaits.TryRemove(id, out _);
            if (open.Count == 0) return;

            var less = await HeldLessAsync(open, cancellationToken);
            foreach (var position in open)
            {
                if (_busy.GetValueOrDefault($"{position.UserId}|{position.StrategyName}") > 0) continue;
                if (await SlWorkOfAsync(position, less, cancellationToken) is not { } origin) continue;
                _slWork[position.Id] = position.Symbol;
                Close(position, origin, "SL order");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Live router: the SL orders could not be looked at; again at the next pass.");
        }
    }

    /// <summary>What the position's SL order needs now, as an intent's origin; null when it is well.</summary>
    private async Task<string?> SlWorkOfAsync(LivePosition position, HashSet<string> less, CancellationToken cancellationToken)
    {
        var now = _log.UtcNow;
        if (position.SlTag is null)
        {
            // An owed exit sells it at the bid already; it asks for its SL order itself when it must wait.
            return position.ExitReason is null && !_exits.ContainsKey(position.Id) && SlWanted(position, now) ? SlOrigin : null;
        }

        if (SlExpired(position)) return SlOrigin;

        if (await ReadSlAsync(position, cancellationToken) is not { } state) return null;
        if (state.Final || SlLost(position, state) || position.SlQuantity != position.Quantity || await SlHitAsync(position, state, cancellationToken)) return SlOrigin;
        if (position.Mode == UpstoxVenue.ModeName && less.Contains(position.Symbol)) return SlOffOrigin;
        if (state.Found) _slWaits.TryRemove(position.Id, out _);
        return null;
    }

    /// <summary>
    /// Contracts of which Upstox holds fewer units than the desk's SL orders
    /// would sell, two looks in a row: closed there by hand, and an SL order
    /// left behind would open a short.
    /// </summary>
    private async Task<HashSet<string>> HeldLessAsync(List<LivePosition> open, CancellationToken cancellationToken)
    {
        var guarded = open.Where(x => x.Mode == UpstoxVenue.ModeName && x.SlTag is not null).GroupBy(x => x.Symbol)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.SlQuantity ?? 0), StringComparer.Ordinal);
        foreach (string gone in _heldLess.Keys.Where(s => !guarded.ContainsKey(s))) _heldLess.TryRemove(gone, out _);

        var sure = new HashSet<string>(StringComparer.Ordinal);
        if (guarded.Count == 0) return sure;
        try
        {
            var net = await _broker.NetPositionsAsync(guarded.Keys, cancellationToken);
            foreach (var (symbol, units) in guarded)
            {
                if (!net.TryGetValue(symbol, out decimal held)) continue;
                if (held >= units) _heldLess.TryRemove(symbol, out _);
                else if (!_heldLess.TryAdd(symbol, 0)) sure.Add(symbol);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Live router: what Upstox holds was not read beside the SL orders.");
        }

        return sure;
    }

    // ------------------------------------------------------------------ the work, on the script's queue

    private async Task WorkSlAsync(LiveIntent intent, CancellationToken cancellationToken)
    {
        if (await OpenPositionAsync(intent.PositionId!.Value, cancellationToken) is not { } position) return;
        if (position.SlTag is null)
        {
            await ProtectAsync(position.Id, cancellationToken);
            return;
        }

        if (intent.Origin == SlOffOrigin)
        {
            if (!await TakeOffSlAsync(position, cancellationToken)) return;     // still there: seen again at the next look
            if ((await OpenPositionAsync(position.Id, cancellationToken))?.Quantity != position.Quantity) return;   // it had sold, and is booked
            _slWaits[position.Id] = (SlRounds - 1, _log.UtcNow + TimeSpan.FromMinutes(5));                         // one more try, if the look was wrong
            await SlTroubleAsync(position, $"Upstox holds fewer units of {position.Symbol} than its SL order would sell (closed there by hand?), "
                + "so the desk cancelled the SL order: it could have opened a short. Check the position at Upstox.");
            return;
        }

        if (SlExpired(position))
        {
            await ClearSlAsync(position.Id);
            return;
        }

        if (await ReadSlAsync(position, cancellationToken) is not { } state) return;
        if (!state.Final && await SlHitAsync(position, state, cancellationToken))
        {
            await _delay(Poll, cancellationToken);                              // triggered a moment ago: it fills at once, or not at all
            if (await ReadSlAsync(position, cancellationToken) is not { } then) return;
            state = then;
        }

        if (state.Final)
        {
            await BookSlAsync(position, state, cancellationToken);
            if (await OpenPositionAsync(position.Id, cancellationToken) is not { } rest) return;
            if (state.FilledQuantity > 0)
            {
                await TakeOverAsync(rest, "the SL order at the broker sold only a part", cancellationToken);
                return;
            }

            SlWaitMore(position.Id);
            await SlTroubleAsync(position, $"The SL order of {position.Symbol} is gone at the broker ({state.Status}{(state.Message is { Length: > 0 } m ? $": {m}" : "")}) "
                + $"and sold nothing. {SlNext(position.Id)}");
            return;
        }

        if (await SlHitAsync(position, state, cancellationToken))
        {
            await TakeOverAsync(position, "the SL order at the broker was triggered and did not fill", cancellationToken);
            return;
        }

        if (SlLost(position, state))
        {
            await ClearSlAsync(position.Id);
            SlWaitMore(position.Id);
            await SlTroubleAsync(position, $"Upstox has no SL order with tag {position.SlTag}: it was never taken. {SlNext(position.Id)}");
            return;
        }

        if (position.SlQuantity != position.Quantity) await ProtectAsync(position.Id, cancellationToken);
    }

    /// <summary>The broker's SL did not finish the job: the desk sells what is left at the bid, round after round, like every owed exit.</summary>
    private async Task TakeOverAsync(LivePosition position, string why, CancellationToken cancellationToken)
    {
        await SlTroubleAsync(position, $"{char.ToUpperInvariant(why[0])}{why[1..]}: {position.Quantity} units of {position.Symbol} are still held. The desk sells them now at the bid.");
        await CloseOneAsync(SlIntent(position, why) with { Origin = "retry" }, position, keep: 0, cancellationToken);
    }

    /// <summary>
    /// Places the position's SL order, or a new one when its units changed.
    /// Never throws and never holds an entry or an exit up: a position without
    /// one is said aloud, and the desk's own exits go on.
    /// </summary>
    private async Task ProtectAsync(long positionId, CancellationToken cancellationToken)
    {
        LivePosition? position = null;
        try
        {
            position = await OpenPositionAsync(positionId, cancellationToken);
            if (position is null) return;
            _slWork[positionId] = position.Symbol;
            await PlaceSlAsync(position, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Live router: the SL order of position {Id} failed.", positionId);
            SlWaitMore(positionId);
            if (position is not null)
                await SlTroubleAsync(position, $"The SL order of {position.Symbol} failed at the desk ({ex.GetType().Name}). {SlNext(positionId)}");
        }
        finally
        {
            _slWork.TryRemove(positionId, out _);
        }
    }

    private async Task PlaceSlAsync(LivePosition position, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        if (!SlWanted(position, _log.UtcNow)) return;
        var venue = _venues.For(position.Mode);
        bool live = venue.Mode == UpstoxVenue.ModeName;
        if (live && SellInDoubt((await RouteAsync(position.UserId, position.StrategyName, cancellationToken))?.HaltReason, position.Symbol)) return;

        var price = LivePricing.Sl(position.EntryPrice, options.BrokerSlPercent, options.BrokerSlGapPercent, await TickAsync(position.Symbol, cancellationToken));
        if (position.SlTag is not null)
        {
            if (position.SlQuantity == position.Quantity && position.SlTrigger == price?.Trigger) return;
            if (!await TakeOffSlAsync(position, cancellationToken)) return;     // the old one stays; its units are looked at again
            if (await OpenPositionAsync(position.Id, cancellationToken) is not { } left) return;
            position = left;
        }

        string? problem = null;
        if (live && await _broker.WhyNotReadyAsync(cancellationToken) is { } notReady) problem = notReady;
        var quote = await _market.QuoteAsync(position.Symbol, cancellationToken);
        if (price is null)
            problem ??= $"an entry at {Rs(position.EntryPrice)} is too small for one";
        else if (StaleQuote(quote, _log.UtcNow) is null && (quote!.Bid ?? quote.Ltp) <= price.Value.Trigger)
            problem ??= $"the price ({Rs(quote.Bid ?? quote.Ltp)}) is already at or under its level of {Rs(price.Value.Trigger)}";
        if (problem is not null)
        {
            SlWaitMore(position.Id);
            await SlTroubleAsync(position, $"No SL order at the broker for {position.Quantity} units of {position.Symbol}: {problem.TrimEnd('.')}. {SlNext(position.Id)}");
            return;
        }

        var (trigger, limit) = price!.Value;
        int lots = position.Quantity / Math.Max(1, position.LotSize);
        var order = venue.PrepareSl(position.Symbol, position.Quantity, trigger, limit);
        await UpdateSlAsync(position.Id, row =>
        {
            (row.SlTag, row.SlOrderId, row.SlQuantity, row.SlSentUtc) = (order.Tag, null, order.Quantity, _log.UtcNow);
            (row.SlTrigger, row.SlLimit) = (trigger, limit);
        });

        var intent = SlIntent(position);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                order = await venue.PlaceSlAsync(order, lots, cancellationToken);
                break;
            }
            catch (LiveOrderRefusedException ex) when (ex.ByDesk && attempt < SlTries)
            {
                await _delay(Poll, cancellationToken);
            }
            catch (LiveOrderRefusedException ex)
            {
                await ClearSlAsync(position.Id);
                SlWaitMore(position.Id);
                await SlTroubleAsync(position, $"No SL order at the broker for {position.Quantity} units of {position.Symbol}: refused by "
                    + $"{(ex.ByDesk ? "the desk's rules" : "Upstox")} ({ex.Message.TrimEnd('.')}). {SlNext(position.Id)}");
                return;
            }
            catch (LiveOrderUnknownException ex)
            {
                // Its tag stays in the ledger: found later it is worked like any other, and no exit goes beside it.
                await SlTroubleAsync(position, $"What became of the SL order of {position.Symbol} is not known (tag {ex.Tag}). The desk goes on looking for it; check the order book at Upstox.");
                return;
            }
        }

        if (order.OrderIds.Count > 0)
            await UpdateSlAsync(position.Id, row => row.SlOrderId = Trim(string.Join(",", order.OrderIds), 200));
        await _log.WriteAsync(Line(intent, venue.Mode, LiveTradeEventKinds.Sl, LiveTradeSeverity.Info,
            $"{(live ? "SL order at Upstox" : "Would place an SL order")}: SELL {position.Quantity} units when {position.Symbol} trades at {Rs(trigger)}, "
            + $"not under {Rs(limit)} ({options.BrokerSlPercent:0.##}% under the entry of {Rs(position.EntryPrice)}). The script's own exits come first; this is for when the desk cannot.",
            quote, lots: lots, quantity: position.Quantity, price: trigger, orderId: string.Join(",", order.OrderIds), tag: order.Tag, positionId: position.Id));
    }

    /// <summary>
    /// Takes the SL order off before anything else is sold: cancelled, confirmed,
    /// and what it sold until then booked. False when it may still be open;
    /// nothing may be sold then. Unlike an order whose fate is unknown this one
    /// can be cancelled again, so the owner does not have to clear anything.
    /// </summary>
    private async Task<bool> TakeOffSlAsync(LivePosition position, CancellationToken cancellationToken)
    {
        if (position.SlTag is null) return true;
        _slWork[position.Id] = position.Symbol;
        if (SlExpired(position))
        {
            await ClearSlAsync(position.Id);
            return true;
        }

        var state = await CancelledAsync(_venues.For(position.Mode), SlOrder(position), new VenueState(0, null, false, false, "open"), cancellationToken);
        if (!state.Final && !SlLost(position, state)) return false;

        await BookSlAsync(position, state, cancellationToken);
        return true;
    }

    /// <summary>What a finished SL order came to, in the ledger: the units it sold and the order itself go in one save, so neither is counted twice.</summary>
    private async Task BookSlAsync(LivePosition position, VenueState state, CancellationToken cancellationToken)
    {
        int sold = Math.Min(state.FilledQuantity, position.Quantity);
        if (sold <= 0)
        {
            await ClearSlAsync(position.Id);
            return;
        }

        decimal price = state.AveragePrice ?? position.SlLimit ?? 0m;
        var intent = SlIntent(position, $"SL order at the broker (trigger {Rs(position.SlTrigger)})");
        await _log.WriteAsync(Line(intent, position.Mode, LiveTradeEventKinds.Fill, LiveTradeSeverity.Warn,
            $"The SL order {(position.Mode == ShadowVenue.ModeName ? "would have sold" : "at Upstox sold")} {sold} units of {position.Symbol} at {Rs(price)} (trigger {Rs(position.SlTrigger)}).",
            lots: sold / Math.Max(1, position.LotSize), quantity: sold, price: price, tag: position.SlTag, orderId: position.SlOrderId, positionId: position.Id));
        await ReduceLedgerAsync(intent, position.Id, new WorkResult(sold, price, 1, 1, WorkEnd.Done), cancellationToken, position.SlTag);
        await _log.AlertAsync(position.Mode, error: true, $"{Script(intent)}: the SL order sold",
            $"{sold} units of {position.Symbol} at {Rs(price)}; the entry was {Rs(position.EntryPrice)}. Paper goes on by its own rules.",
            $"sl-sold|{position.Id}", position.Symbol, position.RunId);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Where the SL order stands; null when that could not be read, and it is looked at again at the next pass.</summary>
    private async Task<VenueState?> ReadSlAsync(LivePosition position, CancellationToken cancellationToken)
    {
        try
        {
            return await _venues.For(position.Mode).ReadAsync(SlOrder(position), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Live router: the SL order {Tag} was not read.", position.SlTag);
            return null;
        }
    }

    private TimeSpan Poll => TimeSpan.FromSeconds(Math.Clamp(_options.CurrentValue.PollSeconds, 1, Math.Max(1, _options.CurrentValue.FillWaitSeconds)));

    private bool SlWanted(LivePosition position, DateTime now) =>
        _options.CurrentValue.BrokerSl
        && TimeOnly.FromDateTime(IstTime.ToIst(now)) < _options.CurrentValue.SquareOff
        && _market.WhyClosed(position.Symbol, now) is null
        && (!_slWaits.TryGetValue(position.Id, out var wait) || now >= wait.NextUtc);

    /// <summary>An order is good for its day only.</summary>
    private bool SlExpired(LivePosition position) =>
        position.SlSentUtc is { } sent && DateOnly.FromDateTime(IstTime.ToIst(sent)) < _log.TodayIst;

    /// <summary>Sent without an answer, and Upstox still does not know its tag.</summary>
    private bool SlLost(LivePosition position, VenueState state) =>
        !state.Found && position.SlOrderId is null && _log.UtcNow - (position.SlSentUtc ?? DateTime.MinValue) >= SlLostAfter;

    /// <summary>
    /// Whether it went off and is not done. Upstox has no word for "triggered":
    /// an SL order that reads "open" counts only when the price is at its level
    /// too, as an order can read so for a moment while it is taken in.
    /// </summary>
    private async Task<bool> SlHitAsync(LivePosition position, VenueState state, CancellationToken cancellationToken)
    {
        if (state.Final) return false;
        if (state.FilledQuantity > 0) return true;
        if (!state.Triggered) return false;
        var quote = await _market.QuoteAsync(position.Symbol, cancellationToken);
        return StaleQuote(quote, _log.UtcNow) is null && (quote!.Bid ?? quote.Ltp) <= position.SlTrigger;
    }

    private void SlWaitMore(long positionId)
    {
        var now = _log.UtcNow;
        _slWaits.AddOrUpdate(positionId, _ => (1, now + TimeSpan.FromMinutes(1)),
            (_, w) => (w.Rounds + 1, w.Rounds + 1 >= SlRounds ? DateTime.MaxValue : now + TimeSpan.FromMinutes(5)));
    }

    private string SlNext(long positionId) =>
        "The script's own exits go on, but nothing sells it if the desk is down. "
        + (_slWaits.TryGetValue(positionId, out var wait) && wait.NextUtc < DateTime.MaxValue
            ? $"Tried again in {Math.Max(1, (wait.NextUtc - _log.UtcNow).TotalMinutes):0} min."
            : "It is not tried again.");

    private async Task SlTroubleAsync(LivePosition position, string message)
    {
        var intent = SlIntent(position);
        await _log.WriteAsync(Line(intent, position.Mode, LiveTradeEventKinds.Problem, LiveTradeSeverity.Error, message, tag: position.SlTag, positionId: position.Id));
        await _log.AlertAsync(position.Mode, error: true, $"{Script(intent)}: SL order", message, $"sl|{position.Id}|{message.Split(' ')[0]}", position.Symbol, position.RunId);
    }

    private static LiveIntent SlIntent(LivePosition position, string? reason = null) =>
        new(position.UserId, position.StrategyName, position.RunId, string.Empty, position.Symbol, "SELL",
            0, null, ClosedPosition: true, SlOrigin, reason, null, position.Id);

    private static VenueOrder SlOrder(LivePosition position) =>
        new(position.SlTag!, position.SlOrderId?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [], position.Symbol, "SELL",
            position.SlQuantity ?? position.Quantity, position.SlLimit ?? 0m, position.SlTrigger);

    private async Task<LivePosition?> OpenPositionAsync(long positionId, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TradingDbContext>().LivePositions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == positionId && x.Status == "Open" && x.Quantity > 0, cancellationToken);
    }

    private Task ClearSlAsync(long positionId) => UpdateSlAsync(positionId, ClearSl);

    private async Task UpdateSlAsync(long positionId, Action<LivePosition> change)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        change(await db.LivePositions.FirstAsync(x => x.Id == positionId, CancellationToken.None));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static void ClearSl(LivePosition row) =>
        (row.SlTag, row.SlOrderId, row.SlTrigger, row.SlLimit, row.SlQuantity, row.SlSentUtc) = (null, null, null, null, null, null);
}
