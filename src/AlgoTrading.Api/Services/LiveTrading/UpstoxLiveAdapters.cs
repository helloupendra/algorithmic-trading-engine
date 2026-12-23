using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Providers.Upstox;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>
/// The live venue: Upstox, through <see cref="UpstoxOrderClient"/> and so
/// through every rule of <see cref="UpstoxOrderGuard"/> (limit only, index
/// options only, a SELL only closes a long, never retried, a tag on each order).
/// </summary>
/// <remarks>
/// A placement whose answer was lost, or does not say what became of it, is
/// looked up by its tag for a few seconds. Found, it is tracked like any other;
/// not found, the outcome stays unknown and the router stops the script. It is
/// never placed again.
/// </remarks>
public sealed class UpstoxVenue(IServiceScopeFactory scopes, TimeProvider time) : ILiveVenue
{
    public const string ModeName = "LIVE";

    /// <summary>How many times an order with no clear answer is looked up by its tag.</summary>
    private const int TagLooks = 5;

    /// <summary>How many times an order is read back after its cancel.</summary>
    private const int CancelLooks = 5;

    /// <summary>Between two looks.</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);

    /// <summary>Before the first look after a cancel: an exit waits for it.</summary>
    private static readonly TimeSpan FirstGap = TimeSpan.FromMilliseconds(300);

    /// <summary>No new look after this, so slow answers cannot hold the script's queue for minutes.</summary>
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(20);

    public string Mode => ModeName;

    public Task<VenueOrder> PlaceAsync(string symbol, string side, int lots, int quantity, decimal limit, CancellationToken cancellationToken) =>
        SendAsync(new VenueOrder(string.Empty, [], symbol, side, quantity, limit),
            (client, ct) => client.PlaceLimitAsync(new UpstoxOrderRequest(symbol, side, lots, limit), ct), cancellationToken);

    public VenueOrder PrepareSl(string symbol, int quantity, decimal trigger, decimal limit) =>
        new(UpstoxOrderClient.NewTag(), [], symbol, "SELL", quantity, limit, trigger);

    public Task<VenueOrder> PlaceSlAsync(VenueOrder sl, int lots, CancellationToken cancellationToken) =>
        SendAsync(sl, (client, ct) => client.PlaceStopLossAsync(new UpstoxOrderRequest(sl.Symbol, sl.Side, lots, sl.Limit, sl.Trigger), sl.Tag, ct), cancellationToken);

    private async Task<VenueOrder> SendAsync(
        VenueOrder order, Func<UpstoxOrderClient, CancellationToken, Task<UpstoxPlacedOrder>> place, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();
        try
        {
            var placed = await place(client, cancellationToken);
            return order with { Tag = placed.Tag, OrderIds = placed.OrderIds, Quantity = placed.Quantity, Limit = placed.LimitPrice };
        }
        catch (UpstoxOrderRefusedException ex)
        {
            throw new LiveOrderRefusedException(ex.Message, byDesk: true);
        }
        catch (UpstoxOrderUnknownException ex)
        {
            var ids = await FindIdsAsync(client, ex.Tag, cancellationToken);
            if (ids.Count == 0)
                throw new LiveOrderUnknownException($"{ex.Message} The tag was looked up {TagLooks} times and not found.", ex.Tag);

            return order with { Tag = ex.Tag, OrderIds = ids };
        }
        catch (UpstoxApiException ex)
        {
            throw new LiveOrderRefusedException(ex.Message, byDesk: false);
        }
    }

    /// <summary>
    /// The order ids behind a tag, or none. An order can take a moment to show
    /// in the history, so it is looked up a few times before it counts as not found.
    /// </summary>
    private async Task<IReadOnlyList<string>> FindIdsAsync(UpstoxOrderClient client, string tag, CancellationToken cancellationToken)
    {
        long started = time.GetTimestamp();
        for (int look = 1; look <= TagLooks; look++)
        {
            if (look > 1) await Task.Delay(Gap, time, cancellationToken);
            try
            {
                var ids = Ids(await client.FindByTagAsync(tag, cancellationToken));
                if (ids.Count > 0) return ids;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Still unknown: the lookup failed too. Without a sign-in no later one can work.
                if (ex is UpstoxApiException { IsAuthFailure: true }) break;
            }

            if (time.GetElapsedTime(started) > SettleLimit) break;
        }

        return [];
    }

    public async Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();
        return (await ReadWithAsync(client, order, cancellationToken)).State;
    }

    /// <summary>
    /// Cancels what is left and reads it back. A read or a cancel that fails
    /// never ends this early: the cancel is still sent, sent again until Upstox
    /// takes it, and the order comes back as not final when it could not be
    /// confirmed, so the router stops the script and says so.
    /// </summary>
    public async Task<VenueState> CancelAsync(VenueOrder order, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();

        var state = new VenueState(0, null, Final: false, Rejected: false, "not read");
        var ids = order.OrderIds;
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        string? readError = null;
        bool tried = false;
        long started = time.GetTimestamp();

        // Read, cancel, then read back until it is final, a few seconds at most.
        for (int look = 0; look <= CancelLooks; look++)
        {
            if (look > 0) await Task.Delay(look == 1 ? FirstGap : Gap, time, cancellationToken);
            try
            {
                var read = await ReadWithAsync(client, order, cancellationToken);
                readError = null;
                state = read.State;
                if (ids.Count == 0) ids = read.Ids;
                if (state.Final) return state;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                readError = ex.Message;
            }

            // The time limit counts only once a cancel went out: a slow first read must not leave the order open.
            if (look == CancelLooks || (tried && time.GetElapsedTime(started) > SettleLimit)) break;

            foreach (var id in ids)
            {
                if (accepted.Contains(id)) continue;
                tried = true;
                try
                {
                    await client.CancelAsync(id, cancellationToken);
                    accepted.Add(id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Read back next: it may have filled or been cancelled already. If not, it is sent again.
                }
            }
        }

        return readError is null ? state : state with { Found = true, Status = $"{state.Status}, and it could not be read back: {readError}" };
    }

    private static IReadOnlyList<string> Ids(IReadOnlyList<UpstoxOrder> orders) =>
        orders.Select(o => o.OrderId).Where(id => id.Length > 0).ToList();

    private static async Task<(VenueState State, IReadOnlyList<string> Ids)> ReadWithAsync(UpstoxOrderClient client, VenueOrder order, CancellationToken cancellationToken)
    {
        IReadOnlyList<UpstoxOrder> orders;
        if (order.OrderIds.Count > 0)
        {
            var list = new List<UpstoxOrder>();
            foreach (var id in order.OrderIds)
            {
                if (await client.GetOrderAsync(id, cancellationToken) is { } o) list.Add(o);
            }
            orders = list;
        }
        else
        {
            orders = await client.FindByTagAsync(order.Tag, cancellationToken);
        }

        if (orders.Count == 0) return (new VenueState(0, null, Final: false, Rejected: false, "not found yet", Found: false), []);

        decimal filled = orders.Sum(o => o.FilledQuantity ?? (o.Status == "complete" ? o.Quantity : 0));
        decimal value = orders.Sum(o => (o.FilledQuantity ?? (o.Status == "complete" ? o.Quantity : 0)) * (o.AveragePrice ?? 0));
        decimal? average = filled > 0 && value > 0 ? Math.Round(value / filled, 4) : null;
        // Final only when every part of it was read: one Upstox did not return may still be open.
        bool final = orders.Count >= order.OrderIds.Count && orders.All(o => o.IsFinal);
        bool rejected = orders.Any(o => o.Status == "rejected");
        string status = string.Join(", ", orders.Select(o => o.Status).Distinct());
        string? message = orders.Select(o => o.StatusMessage).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
        return (new VenueState((int)filled, average, final, rejected, status, message, Triggered: orders.All(o => o.IsWorking)), Ids(orders));
    }
}

/// <summary>The Upstox account, as the router asks it.</summary>
public sealed class UpstoxLiveAccount(IServiceScopeFactory scopes, IOptionsMonitor<UpstoxSettings> settings, UpstoxInstruments instruments, TimeProvider time) : ILiveBrokerAccount
{
    public async Task<string?> WhyNotReadyAsync(CancellationToken cancellationToken)
    {
        if (!settings.CurrentValue.Orders.Enabled)
            return "Upstox orders are switched off (UPSTOX_ORDERS_ENABLED).";

        await using var scope = scopes.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IBrokerSessionStore>();
        var session = await sessions.GetForProviderAsync(UpstoxProvider.Key, cancellationToken);
        return session is null || !session.IsAuthenticatedAt(time.GetUtcNow().UtcDateTime)
            ? "Upstox is not signed in today. Sign in on Connectors → Upstox."
            : null;
    }

    public async Task<decimal?> AvailableMarginAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var account = scope.ServiceProvider.GetRequiredService<UpstoxApiClient>();
        var read = await account.ReadAccountAsync(cancellationToken);
        return read.Funds?.AvailableMargin;
    }

    public async Task<decimal?> TickSizeAsync(string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var instrument = await instruments.ResolveAsync(symbol, cancellationToken);
            return instrument is { TickSize: > 0 } ? instrument.TickSize : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, decimal>> NetPositionsAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var account = scope.ServiceProvider.GetRequiredService<UpstoxApiClient>();
        var positions = await account.PositionsAsync(cancellationToken);
        var keys = await KeysAsync(symbols, cancellationToken);

        // A contract the desk cannot name at Upstox is left out: "not known" must not read as "none held".
        var result = keys.Values.Distinct(StringComparer.Ordinal).ToDictionary(s => s, _ => 0m, StringComparer.Ordinal);
        foreach (var p in positions)
        {
            if (keys.TryGetValue(p.InstrumentToken, out var symbol)) result[symbol] += p.Quantity;
        }

        return result;
    }

    public async Task<IReadOnlyList<BrokerContract>> ContractsAsync(IReadOnlyCollection<string> symbols, IReadOnlySet<string> known, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var orders = await scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>().GetOrderBookAsync(cancellationToken);
        var positions = await scope.ServiceProvider.GetRequiredService<UpstoxApiClient>().PositionsAsync(cancellationToken);
        return Contracts(await KeysAsync(symbols, cancellationToken), positions, orders, known);
    }

    /// <summary>The account's positions and the day's order book, put together per contract.</summary>
    /// <param name="keys">Upstox's instrument key to the desk's symbol, for the contracts the desk asks about.</param>
    /// <param name="known">Tags of SL orders the desk keeps open.</param>
    public static IReadOnlyList<BrokerContract> Contracts(
        IReadOnlyDictionary<string, string> keys, IReadOnlyList<UpstoxPosition> positions, IReadOnlyList<UpstoxOrder> orders,
        IReadOnlySet<string>? known = null)
    {
        var held = positions.ToLookup(p => p.InstrumentToken.Length > 0 ? p.InstrumentToken : p.TradingSymbol, StringComparer.Ordinal);
        var desk = orders.Where(IsDesk).ToLookup(o => o.InstrumentToken.Length > 0 ? o.InstrumentToken : o.TradingSymbol, StringComparer.Ordinal);

        var result = new List<BrokerContract>();
        foreach (var key in keys.Keys.Union(held.Where(g => g.Sum(p => p.Quantity) != 0).Select(g => g.Key)).Union(desk.Select(g => g.Key)))
        {
            string name = keys.TryGetValue(key, out var symbol) ? symbol
                : held[key].Select(p => p.TradingSymbol).Concat(desk[key].Select(o => o.TradingSymbol)).FirstOrDefault(n => n.Length > 0) ?? key;
            var traded = desk[key].Where(o => Filled(o) > 0 || !o.IsFinal).ToList();
            var open = desk[key].FirstOrDefault(o => !o.IsFinal && known?.Contains(o.Tag) != true);
            result.Add(new BrokerContract(
                name,
                held[key].Sum(p => p.Quantity),
                traded.Sum(o => string.Equals(o.TransactionType, "SELL", StringComparison.OrdinalIgnoreCase) ? -Filled(o) : Filled(o)),
                traded.Select(o => o.Tag).Distinct(StringComparer.Ordinal).ToList(),
                open is null ? null : $"{open.TransactionType.ToUpperInvariant()} {name}, {open.Quantity:0} units at {LiveOrderRouter.Rs(open.Price)}, tag {open.Tag}"));
        }

        return result;

        static decimal Filled(UpstoxOrder o) => o.FilledQuantity ?? (o.Status == "complete" ? o.Quantity : 0);
    }

    private static bool IsDesk(UpstoxOrder order) => order.Tag.StartsWith("ofno-", StringComparison.Ordinal);

    private async Task<Dictionary<string, string>> KeysAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var symbol in symbols)
        {
            if (await instruments.ResolveAsync(symbol, cancellationToken) is { } i) keys[i.InstrumentKey] = symbol;
        }

        return keys;
    }

    public async Task<int> CancelOpenDeskOrdersAsync(IReadOnlySet<string> keep, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();
        var book = await client.GetOrderBookAsync(cancellationToken);
        int cancelled = 0;
        foreach (var order in book.Where(o => !o.IsFinal && IsDesk(o) && !keep.Contains(o.Tag)))
        {
            try
            {
                await client.CancelAsync(order.OrderId, cancellationToken);
                cancelled++;
            }
            catch (UpstoxApiException)
            {
                // Reported by the caller through the count.
            }
        }

        return cancelled;
    }
}
