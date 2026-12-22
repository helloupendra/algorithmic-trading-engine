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
/// A placement whose answer was lost is looked up by its tag once. Found, it is
/// tracked like any other; not found, the outcome stays unknown and the router
/// stops the script. It is never placed again.
/// </remarks>
public sealed class UpstoxVenue(IServiceScopeFactory scopes, TimeProvider time) : ILiveVenue
{
    public const string ModeName = "LIVE";

    public string Mode => ModeName;

    public async Task<VenueOrder> PlaceAsync(string symbol, string side, int lots, int quantity, decimal limit, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();
        try
        {
            var placed = await client.PlaceLimitAsync(new UpstoxOrderRequest(symbol, side, lots, limit), cancellationToken);
            return new VenueOrder(placed.Tag, placed.OrderIds, symbol, side, placed.Quantity, placed.LimitPrice);
        }
        catch (UpstoxOrderRefusedException ex)
        {
            throw new LiveOrderRefusedException(ex.Message, byDesk: true);
        }
        catch (UpstoxOrderUnknownException ex)
        {
            IReadOnlyList<UpstoxOrder> found = [];
            try
            {
                found = await client.FindByTagAsync(ex.Tag, cancellationToken);
            }
            catch (UpstoxApiException)
            {
                // Still unknown: the lookup failed too.
            }

            if (found.Count == 0)
                throw new LiveOrderUnknownException($"{ex.Message} The tag was looked up and not found yet.", ex.Tag);

            return new VenueOrder(ex.Tag, found.Select(o => o.OrderId).Where(id => id.Length > 0).ToList(), symbol, side, quantity, limit);
        }
        catch (UpstoxApiException ex)
        {
            throw new LiveOrderRefusedException(ex.Message, byDesk: false);
        }
    }

    public async Task<VenueState> ReadAsync(VenueOrder order, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();
        return await ReadWithAsync(client, order, cancellationToken);
    }

    public async Task<VenueState> CancelAsync(VenueOrder order, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();

        var state = await ReadWithAsync(client, order, cancellationToken);
        if (state.Final) return state;

        foreach (var id in order.OrderIds)
        {
            try
            {
                await client.CancelAsync(id, cancellationToken);
            }
            catch (UpstoxApiException)
            {
                // Read back below: it may have filled or been cancelled already.
            }
        }

        // Read back until it is final, a few seconds at most.
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
            state = await ReadWithAsync(client, order, cancellationToken);
            if (state.Final) return state;
        }

        return state;
    }

    private static async Task<VenueState> ReadWithAsync(UpstoxOrderClient client, VenueOrder order, CancellationToken cancellationToken)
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

        if (orders.Count == 0) return new VenueState(0, null, Final: false, Rejected: false, "not found yet");

        decimal filled = orders.Sum(o => o.FilledQuantity ?? (o.Status == "complete" ? o.Quantity : 0));
        decimal value = orders.Sum(o => (o.FilledQuantity ?? (o.Status == "complete" ? o.Quantity : 0)) * (o.AveragePrice ?? 0));
        decimal? average = filled > 0 && value > 0 ? Math.Round(value / filled, 4) : null;
        bool final = orders.All(o => o.IsFinal);
        bool rejected = orders.Any(o => o.Status == "rejected");
        string status = string.Join(", ", orders.Select(o => o.Status).Distinct());
        string? message = orders.Select(o => o.StatusMessage).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));
        return new VenueState((int)filled, average, final, rejected, status, message);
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

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var symbol in symbols)
        {
            if (await instruments.ResolveAsync(symbol, cancellationToken) is { } i) keys[i.InstrumentKey] = symbol;
        }

        var result = symbols.ToDictionary(s => s, _ => 0m, StringComparer.Ordinal);
        foreach (var p in positions)
        {
            if (keys.TryGetValue(p.InstrumentToken, out var symbol)) result[symbol] += p.Quantity;
            else if (p.Quantity != 0) result[$"(other) {p.TradingSymbol}"] = p.Quantity;
        }

        return result;
    }

    public async Task<int> CancelOpenDeskOrdersAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<UpstoxOrderClient>();
        var book = await client.GetOrderBookAsync(cancellationToken);
        int cancelled = 0;
        foreach (var order in book.Where(o => !o.IsFinal && o.Tag.StartsWith("ofno-", StringComparison.Ordinal)))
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
