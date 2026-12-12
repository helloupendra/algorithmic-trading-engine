using AlgoTrading.Contracts.Strategies;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;
using AlgoTrading.Domain.Constants;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/runs</c>: the desk's live paper runs and their P&amp;L, read-only: by day or by strategy over a
/// range, the runs themselves, or one day's trades (the legs opened or closed that day, and those still open).
/// </summary>
/// <remarks>
/// <para>
/// The figures are the Desk's own (<see cref="LiveRunHistoryBuilder"/>, as the Runs page and the desk assistant's
/// <c>get_runs</c>): net = realized − charges, plus the open legs marked to the latest quote while a run is active.
/// Recaps (replays of a past day) and alert-only runs are left out, as the Desk leaves them out.
/// </para>
/// <para>
/// A range is at most <see cref="MaxDays"/> days and <see cref="MaxRuns"/> runs, read a page of
/// <see cref="LiveRunHistoryFilter.MaxTake"/> at a time. Accounts are named by user name only; nothing else of a user
/// is read.
/// </para>
/// </remarks>
public sealed class GatewayRuns(TradingDbContext db, LiveRunHistoryBuilder history)
{
    public const int DefaultDays = 7, MaxDays = 31, DefaultLimit = 50, MaxLimit = 100, MaxRuns = 2000;

    public const string Source = "the desk's live paper runs (simulation_runs, paper_positions), figured as the Desk's Runs page figures them";

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("view", "from", "to", "date", "strategy", "account", "limit");
        string view = query.OneOf("view", "days", "strategies", "runs", "trades") ?? "days";
        string? strategy = query.Text("strategy", 60);
        string? account = query.Text("account", 100);
        int limit = query.Int("limit", 1, MaxLimit) ?? DefaultLimit;

        if (view == "trades")
        {
            if (query.Text("from", 20) is not null || query.Text("to", 20) is not null)
                throw DataGatewayRefusal.BadRequest("view=trades is one day: give date=yyyy-MM-dd (today by default), not from and to.");
            return await TradesAsync(query, strategy, account, limit, cancellationToken);
        }

        if (query.Text("date", 20) is not null)
            throw DataGatewayRefusal.BadRequest($"view={view} takes from and to; date is for view=trades. For one day, give from and to the same date.");
        var (from, to) = query.Range("from", "to", DefaultDays, MaxDays);

        var (runs, cut) = await RunsAsync(from, to, includeStillRunning: view == "runs" && to == query.Today, cancellationToken);
        var rows = runs
            .Where(r => r.Role != "alerts")
            .Where(r => account is null || string.Equals(r.UserName, account, StringComparison.OrdinalIgnoreCase))
            .Where(r => StrategyNames.Matches(r.StrategyName, strategy))
            .ToList();

        List<object> list = view switch
        {
            "days" => rows.GroupBy(r => IstTime.DateOf(r.StartedUtc)).OrderByDescending(g => g.Key).Select(g => Group(Date(g.Key), null, g.ToList())).ToList(),
            "strategies" => rows.GroupBy(r => r.StrategyName).OrderByDescending(g => g.Sum(Net)).Select(g => Group(null, g.Key, g.ToList())).ToList(),
            _ => rows.OrderByDescending(r => r.StartedUtc).ThenByDescending(r => r.RunId).Select(RunRow).ToList(),
        };
        bool truncated = cut || list.Count > limit;
        var shown = list.Take(limit).ToList();

        return new DataGatewayAnswer
        {
            Dataset = "runs",
            AsOfIst = Ist(query.NowUtc),
            Source = Source,
            Query = new { view, from = Date(from), to = Date(to), strategy, account, limit },
            Rows = shown.Count,
            Truncated = truncated,
            Note = "Rupees. netPnl = realized − charges, plus open legs marked to the latest quote while a run is active. Days are the IST days the runs started."
                   + (cut ? $" More than {MaxRuns} runs in the range: only the newest {MaxRuns} are counted; ask for a shorter range." : string.Empty),
            Summary = new
            {
                runs = rows.Count,
                active = rows.Count(r => r.IsActive),
                netPnl = Money(rows.Sum(Net)),
                winners = rows.Count(r => Net(r) > 0),
                losers = rows.Count(r => Net(r) < 0),
                byAccount = rows.GroupBy(r => r.UserName ?? "?").OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new { account = g.Key, runs = g.Count(), netPnl = Money(g.Sum(Net)) }).ToList(),
            },
            Items = shown,
        };
    }

    // ------------------------------------------------------------------
    // One day's trades
    // ------------------------------------------------------------------

    private async Task<DataGatewayAnswer> TradesAsync(DataGatewayQuery query, string? strategy, string? account, int limit, CancellationToken cancellationToken)
    {
        var day = query.Date("date") ?? query.Today;
        if (day > query.Today) throw DataGatewayRefusal.BadRequest($"date is in the future; today is {Date(query.Today)} (IST).");

        // The day's runs and the books carried into it, as the Desk lists them.
        var runs = (await history.ListTradingDayAsync(day, cancellationToken))
            .Where(r => r.Role != "alerts")
            .Where(r => account is null || string.Equals(r.UserName, account, StringComparison.OrdinalIgnoreCase))
            .Where(r => StrategyNames.Matches(r.StrategyName, strategy))
            .ToDictionary(r => r.RunId);
        var ids = runs.Keys.ToList();

        var start = IstTime.StartOfDayUtc(day);
        var end = IstTime.StartOfDayUtc(day.AddDays(1));
        var legs = ids.Count == 0
            ? []
            : await db.PaperPositions.AsNoTracking()
                .Where(p => ids.Contains(p.SimulationRunId)
                            && ((p.OpenedUtc >= start && p.OpenedUtc < end)
                                || (p.ClosedUtc >= start && p.ClosedUtc < end)
                                || (p.Status == "Open" && p.OpenedUtc < end)))
                .OrderByDescending(p => p.ClosedUtc ?? p.OpenedUtc).ThenByDescending(p => p.Id)
                .Take(limit + 1)
                .Select(p => new { p.Id, p.SimulationRunId, p.Symbol, p.Direction, p.Quantity, p.AveragePrice, p.LastMarkPrice, p.Status, p.OpenedUtc, p.ClosedUtc, p.RealizedPnl, p.UnrealizedPnl })
                .ToListAsync(cancellationToken);
        bool truncated = legs.Count > limit;
        if (truncated) legs.RemoveAt(legs.Count - 1);

        var items = legs.Select(p => new
        {
            runId = p.SimulationRunId,
            strategy = runs[p.SimulationRunId].StrategyName,
            name = StrategyNames.Display(runs[p.SimulationRunId].StrategyName),
            account = runs[p.SimulationRunId].UserName,
            symbol = p.Symbol,
            direction = p.Direction,
            quantity = p.Quantity,
            entryPrice = Money(p.AveragePrice),
            lastPrice = Money(p.LastMarkPrice),
            status = p.Status,
            openedIst = Ist(p.OpenedUtc),
            closedIst = Ist(p.ClosedUtc),
            realizedPnl = p.Status == "Open" ? null : Money(p.RealizedPnl),
            unrealizedPnl = p.Status == "Open" ? Money(p.UnrealizedPnl) : null,
        }).ToList();

        var dayRuns = runs.Values.ToList();
        return new DataGatewayAnswer
        {
            Dataset = "runs",
            AsOfIst = Ist(query.NowUtc),
            Source = Source,
            Query = new { view = "trades", date = Date(day), strategy, account, limit, order = "latest first" },
            Rows = items.Count,
            Truncated = truncated,
            Note = "Each row is a leg (a paper position): opened or closed on the day, or still open. Rupees; quantity in units (lots × lot size). An open leg's unrealizedPnl is at its last stored mark.",
            Summary = new
            {
                date = Date(day),
                runs = dayRuns.Count,
                active = dayRuns.Count(r => r.IsActive),
                netPnl = Money(dayRuns.Sum(Net)),
                note = "netPnl is the runs' whole P&L (a run carried in from an earlier day counts whole), as on the Desk.",
            },
            Items = items,
        };
    }

    // ------------------------------------------------------------------
    // Reading and shaping
    // ------------------------------------------------------------------

    /// <summary>The runs started in [from, to], a page at a time, and whether <see cref="MaxRuns"/> cut them.</summary>
    private async Task<(List<LiveRunSummaryResponse> Runs, bool Cut)> RunsAsync(DateOnly from, DateOnly to, bool includeStillRunning, CancellationToken cancellationToken)
    {
        var runs = new List<LiveRunSummaryResponse>();
        int take = LiveRunHistoryFilter.MaxTake;
        bool cut = false;
        for (int skip = 0; ; skip += take)
        {
            var page = await history.ListAsync(new LiveRunHistoryFilter(null, null, null, null, from, to, take, skip), cancellationToken);
            runs.AddRange(page);
            if (page.Count < take) break;
            if (runs.Count >= MaxRuns)
            {
                cut = (await history.ListAsync(new LiveRunHistoryFilter(null, null, null, null, from, to, 1, runs.Count), cancellationToken)).Count > 0;
                break;
            }
        }

        if (includeStillRunning)
        {
            var running = await history.ListAsync(
                new LiveRunHistoryFilter(null, null, null, StrategyRunControl.RunStatusRunning, null, null, take, 0), cancellationToken);
            runs = runs.Concat(running).GroupBy(r => r.RunId).Select(g => g.First()).ToList();
        }

        return (runs, cut);
    }

    private static object Group(string? date, string? strategy, List<LiveRunSummaryResponse> runs)
    {
        var best = runs.MaxBy(Net)!;
        var worst = runs.MinBy(Net)!;
        return new
        {
            date,
            strategy,
            name = strategy is null ? null : StrategyNames.Display(strategy),
            runs = runs.Count,
            netPnl = Money(runs.Sum(Net)),
            realizedPnl = Money(runs.Sum(r => r.GrossPnl)),
            charges = Money(runs.Sum(r => r.Charges)),
            winners = runs.Count(r => Net(r) > 0),
            losers = runs.Count(r => Net(r) < 0),
            best = new { runId = best.RunId, strategy = best.StrategyName, name = StrategyNames.Display(best.StrategyName), netPnl = Money(Net(best)) },
            worst = new { runId = worst.RunId, strategy = worst.StrategyName, name = StrategyNames.Display(worst.StrategyName), netPnl = Money(Net(worst)) },
        };
    }

    private static object RunRow(LiveRunSummaryResponse r) => new
    {
        runId = r.RunId,
        strategy = r.StrategyName,
        name = StrategyNames.Display(r.StrategyName),
        account = r.UserName,
        underlying = r.Underlying,
        status = r.Status,
        active = r.IsActive ? true : (bool?)null,
        startedIst = Ist(r.StartedUtc),
        stoppedIst = Ist(r.StoppedUtc),
        stopReason = AiTools.AiToolFormat.Text(LiveRunHistoryBuilder.ShortStopReason(r.StopReason), 160),
        lots = r.Lots,
        netPnl = Money(Net(r)),
        realizedPnl = Money(r.GrossPnl),
        unrealizedPnl = r.IsActive ? Money(r.UnrealizedPnl) : null,
        charges = Money(r.Charges),
        closedTrades = r.Trades,
        openLegs = r.OpenPositions > 0 ? r.OpenPositions : (int?)null,
    };

    /// <summary>The Desk's net: realized − charges, plus the open legs marked while the run is active.</summary>
    private static decimal Net(LiveRunSummaryResponse r) => r.GrossPnl - r.Charges + (r.IsActive ? r.UnrealizedPnl : 0m);
}
