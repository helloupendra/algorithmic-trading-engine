using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/positions</c>: the open legs of today's runs and of the books carried into today, as the console's
/// Today page counts them: contract, side, lots and lot size, entry, the price it is marked at and when that price was
/// taken, unrealized P&amp;L, and the leg's own stop and target.
/// </summary>
/// <remarks>
/// A leg is valued as its run's card values it (<see cref="RunPnl.UnrealizedByPositionAsync"/>): at the latest live
/// quote the desk holds for the contract, or at the engine's last stored mark when it holds none. The answer says
/// which, and when that price was taken, so a stale price is never passed off as a live one.
/// </remarks>
public sealed class GatewayPositions(TradingDbContext db, LiveRunHistoryBuilder history, RunPnl pnl, ILotSizeResolver lotSizes)
{
    public const int DefaultLimit = 100, MaxLimit = 200;

    /// <summary>More open legs than this on one desk is a fault; the totals stop counting there and say so.</summary>
    public const int MaxLegs = 2000;

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("account", "strategy", "underlying", "limit");
        string? account = query.Text("account", 100);
        string? strategy = query.Text("strategy", 60);
        string? underlying = query.Text("underlying", 30)?.ToUpperInvariant();
        int limit = query.Int("limit", 1, MaxLimit) ?? DefaultLimit;
        var day = query.Today;

        var runs = (await history.ListTradingDayAsync(day, cancellationToken))
            .Where(r => account is null || string.Equals(r.UserName, account, StringComparison.OrdinalIgnoreCase))
            .Where(r => StrategyNames.Matches(r.StrategyName, strategy))
            .ToDictionary(r => r.RunId);
        var ids = runs.Keys.ToList();

        var legs = ids.Count == 0
            ? []
            : await db.PaperPositions.AsNoTracking()
                .Where(p => ids.Contains(p.SimulationRunId) && p.Status == "Open")
                .OrderBy(p => p.SimulationRunId).ThenBy(p => p.OpenedUtc).ThenBy(p => p.Id)
                .Take(MaxLegs + 1)
                .Select(p => new
                {
                    p.Id, p.SimulationRunId, p.Symbol, p.Direction, p.Quantity, p.AveragePrice, p.LastMarkPrice, p.RealizedPnl,
                    p.StopLossPrice, p.TargetPrice, p.CarryForward, p.OpenedUtc, p.UpdatedUtc,
                })
                .ToListAsync(cancellationToken);
        bool cut = legs.Count > MaxLegs;
        if (cut) legs.RemoveAt(legs.Count - 1);

        var rows = legs
            .Select(p => (Leg: p, Option: UnderlyingCatalog.ParseOptionSymbol(p.Symbol)))
            .Where(x => underlying is null || string.Equals(x.Option?.Underlying ?? runs[x.Leg.SimulationRunId].Underlying, underlying, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // The run card's own valuation, the quotes it was taken at, and each contract's lot size.
        var unrealized = await pnl.UnrealizedByPositionAsync(rows.Select(x => x.Leg.Id).ToList(), cancellationToken);
        var symbols = rows.Select(x => x.Leg.Symbol).Distinct(StringComparer.Ordinal).ToList();
        var quotes = symbols.Count == 0
            ? []
            : (await db.LiveQuotesLatest.AsNoTracking()
                    .Where(q => symbols.Contains(q.Symbol) && q.LastTradedPrice > 0)
                    .Select(q => new { q.Symbol, q.LastTradedPrice, q.UpdatedUtc })
                    .ToListAsync(cancellationToken))
                .GroupBy(q => q.Symbol, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var sizes = await lotSizes.ResolveManyAsync(symbols, cancellationToken);

        var shown = rows.Take(limit).Select(x =>
        {
            var p = x.Leg;
            var run = runs[p.SimulationRunId];
            var quote = quotes.GetValueOrDefault(p.Symbol);
            return new
            {
                runId = p.SimulationRunId,
                strategy = run.StrategyName,
                name = StrategyNames.Display(run.StrategyName),
                account = run.UserName,
                symbol = p.Symbol,
                underlying = x.Option?.Underlying ?? run.Underlying,
                expiry = x.Option?.Expiry is DateOnly e ? Date(e) : null,
                strike = x.Option?.Strike,
                optionType = x.Option?.OptionType,
                direction = p.Direction,
                lots = p.Quantity,
                lotSize = FillCharges.LotSizeOf(sizes, p.Symbol),
                entryPrice = Money(p.AveragePrice),
                price = Money(quote?.LastTradedPrice ?? p.LastMarkPrice),
                priceFrom = quote is null ? "the engine's last mark" : "the latest live quote",
                priceIst = Ist(quote?.UpdatedUtc ?? p.UpdatedUtc),
                unrealizedPnl = Money(unrealized.GetValueOrDefault(p.Id)),
                realizedPnl = p.RealizedPnl == 0 ? null : Money(p.RealizedPnl),
                stopLossPrice = Money(p.StopLossPrice),
                targetPrice = Money(p.TargetPrice),
                carryForward = p.CarryForward ? true : (bool?)null,
                openedIst = Ist(p.OpenedUtc),
            };
        }).ToList();

        return new DataGatewayAnswer
        {
            Dataset = "positions",
            AsOfIst = Ist(query.NowUtc),
            Source = "the open legs (paper_positions) of the runs on the console's Today page, valued as their run cards value them",
            Query = new { date = Date(day), account, strategy, underlying, limit },
            Rows = shown.Count,
            Truncated = cut || rows.Count > shown.Count,
            Note = "Each row is an open leg, by run then by when it opened. Rupees. lots × lotSize is the units held. price is the latest live quote "
                   + "the desk holds for the contract, or the engine's last mark when it holds none (priceFrom says which; priceIst is when it was taken): "
                   + "an old priceIst means a stale price. unrealizedPnl is at that price; realizedPnl is a partial close's, when there was one. "
                   + "carryForward marks a leg kept open past the close."
                   + (cut ? $" More than {MaxLegs} open legs: the totals count the first {MaxLegs}." : string.Empty),
            Summary = new
            {
                date = Date(day),
                openLegs = rows.Count,
                runs = rows.Select(x => x.Leg.SimulationRunId).Distinct().Count(),
                unrealizedPnl = Money(rows.Sum(x => unrealized.GetValueOrDefault(x.Leg.Id))),
            },
            Items = shown,
        };
    }
}
