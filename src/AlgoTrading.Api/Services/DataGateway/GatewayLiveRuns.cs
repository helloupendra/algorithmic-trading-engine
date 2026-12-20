using AlgoTrading.Api.Services.Today;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Services;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/live-runs</c>: today's runs and the books carried into today, each with its P&amp;L, lots, open legs
/// and configured risk rules: the rows of the console's Today page, with the run's own fields beside them.
/// </summary>
/// <remarks>
/// One list (<see cref="LiveRunHistoryBuilder.ListTradingDayAsync"/>) feeds both the figures, through
/// <see cref="TodayBuilder.TradingAsync(DateOnly, IReadOnlyList{AlgoTrading.Contracts.Strategies.LiveRunSummaryResponse}, CancellationToken)"/>,
/// and the run's own fields, so they cannot disagree. The trailing stop's peak and the profit lock's best so far are
/// kept in the risk guard's memory, not stored, and are not shown.
/// </remarks>
public sealed class GatewayLiveRuns(LiveRunHistoryBuilder history, TodayBuilder today)
{
    public const int DefaultLimit = 50, MaxLimit = 100;

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("state", "account", "strategy", "limit");
        string state = query.OneOf("state", "all", "live", "stopped") ?? "all";
        string? account = query.Text("account", 100);
        string? strategy = query.Text("strategy", 60);
        int limit = query.Int("limit", 1, MaxLimit) ?? DefaultLimit;
        var day = query.Today;

        var runs = await history.ListTradingDayAsync(day, cancellationToken);
        var trading = await today.TradingAsync(day, runs, cancellationToken);
        var own = runs.ToDictionary(r => r.RunId);

        var rows = trading.Runs
            .Where(r => state == "all" || (state == "live" ? r.Status == "Running" : r.Status != "Running" && !GatewayDeskParts.IsManualBook(r.Strategy)))
            .Where(r => account is null || string.Equals(r.UserName, account, StringComparison.OrdinalIgnoreCase))
            .Where(r => StrategyNames.Matches(r.Strategy, strategy))
            .ToList();
        var shown = rows.Take(limit).Select(r =>
        {
            var run = own[r.RunId];
            return new
            {
                runId = r.RunId,
                strategy = r.Strategy,
                name = StrategyNames.Display(r.Strategy),
                account = r.UserName,
                underlying = r.Underlying,
                status = r.Status,
                lots = run.Lots,
                lotSize = run.LotSize,
                netPnl = Money(r.Net),
                realizedNet = Money(r.RealizedNet),
                unrealized = Money(r.Unrealized),
                charges = Money(r.Charges),
                trades = r.Trades,
                openLegs = run.OpenPositions,
                capitalUsed = Money(run.CapitalUsed),
                startedIst = Ist(r.StartedUtc),
                stoppedIst = Ist(r.StoppedUtc),
                stopReason = AiTools.AiToolFormat.Text(LiveRunHistoryBuilder.ShortStopReason(r.StopReason), 160),
                risk = GatewayDeskParts.Rules(run.Risk),
            };
        }).ToList();

        return new DataGatewayAnswer
        {
            Dataset = "live-runs",
            AsOfIst = Ist(query.NowUtc),
            Source = "the console's Today page: today's runs and the books carried into today (recaps left out)",
            Query = new { date = Date(day), state, account, strategy, limit },
            Rows = shown.Count,
            Truncated = rows.Count > shown.Count,
            Note = "Worst net first, as on the Today page. Rupees: netPnl = realizedNet + unrealized (open legs at the latest live quote, or the "
                   + "engine's last mark without one). lots is the run's lots per entry, lotSize the contract's units per lot. "
                   + "a run carried in from an earlier day counts whole. status is Running, Manual book (the manual orders' book), or how the run ended. "
                   + "risk is the run's configured exits (overall rupees, group rupees, leg points or percent); the trail's peak and the profit lock's "
                   + "best so far live in the risk guard's memory and are not shown. Open legs: /api/data/positions.",
            Summary = new
            {
                date = Date(day),
                runs = rows.Count,
                live = rows.Count(r => r.Status == "Running"),
                netPnl = Money(rows.Sum(r => r.Net)),
                openLegs = rows.Sum(r => own[r.RunId].OpenPositions),
            },
            Items = shown,
        };
    }
}
