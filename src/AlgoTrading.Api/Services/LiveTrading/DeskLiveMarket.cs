using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>The desk's own view of the market, as the live router reads it.</summary>
public sealed class DeskLiveMarket(IServiceScopeFactory scopes, IMarketSessionService sessions) : ILiveMarket
{
    public async Task<LiveQuote?> QuoteAsync(string symbol, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var row = await db.LiveQuotesLatest.AsNoTracking()
            .Where(x => x.Symbol == symbol)
            .Select(x => new { x.LastTradedPrice, x.BidPrice, x.AskPrice, x.UpdatedUtc })
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null) return null;

        var updated = row.UpdatedUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(row.UpdatedUtc, DateTimeKind.Utc)
            : row.UpdatedUtc.ToUniversalTime();
        // A zero is a feed's "not traded yet", never a price.
        return new LiveQuote(Positive(row.LastTradedPrice), Positive(row.BidPrice), Positive(row.AskPrice), updated);
    }

    public async Task<int> LotSizeAsync(string symbol, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var lots = scope.ServiceProvider.GetRequiredService<ILotSizeResolver>();
        return (await lots.ResolveAsync(symbol, cancellationToken)).LotSize;
    }

    public string? WhyClosed(string symbol, DateTime utcNow)
    {
        int colon = symbol.IndexOf(':');
        string exchange = colon > 0 ? symbol[..colon].Trim().ToUpperInvariant() : "NSE";
        try
        {
            return sessions.IsMarketOpen(utcNow, exchange, EquityMarketHours.SegmentOf(symbol))
                ? null
                : $"the {exchange} market is closed";
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    public async Task<bool> KillSwitchOnAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var risk = scope.ServiceProvider.GetRequiredService<IRiskManagementService>();
        return (await risk.GetKillSwitchStateAsync(cancellationToken)).IsActive;
    }

    public async Task<int> PaperOpenLotsAsync(long runId, string symbol, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        return await db.PaperPositions.AsNoTracking()
            .Where(x => x.SimulationRunId == runId && x.Symbol == symbol && x.Status == "Open")
            .SumAsync(x => x.Direction == "SHORT" ? -x.Quantity : x.Quantity, cancellationToken);
    }

    private static decimal? Positive(decimal? value) => value is > 0 ? value : null;
}
