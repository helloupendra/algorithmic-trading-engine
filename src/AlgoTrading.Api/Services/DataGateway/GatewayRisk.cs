using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/risk</c>: what holds the desk's orders back: the kill switch, the platform's limits, and for each
/// live run its net today against the daily-loss limit, with the room left and its configured exits.
/// </summary>
/// <remarks>
/// <para>
/// The daily-loss limit is per run and per IST day, after charges: the order gate refuses a run's next order once
/// that run's net today is below it (<see cref="RiskManagementService"/>). Each run's net today here is read by the
/// gate's own reader (<see cref="DailyLoss.ReadAsync"/>), so the answer is the number the gate acts on, which for a
/// run carried in from an earlier day differs from its whole-run net on the Today page.
/// </para>
/// <para>
/// The trailing stop's peak and the profit lock's best so far are kept in the risk guard's memory and are not
/// shown; the rules are.
/// </para>
/// </remarks>
public sealed class GatewayRisk(
    TradingDbContext db,
    LiveRunHistoryBuilder history,
    IRiskManagementService risk,
    IRiskLimitsStore limitsStore,
    ILotSizeResolver lotSizes)
{
    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only("account");
        string? account = query.Text("account", 100);
        var now = query.NowUtc;
        var day = query.Today;

        var killSwitch = await risk.GetKillSwitchStateAsync(cancellationToken);
        var limits = limitsStore.GetLimits();
        var all = await history.ListTradingDayAsync(day, cancellationToken);
        var live = all.Where(r => r.IsActive || r.Status is "Running" or "Stopping").ToList();
        var runs = live
            .Where(r => account is null || string.Equals(r.UserName, account, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.RunId)
            .ToList();

        var items = new List<object>();
        foreach (var r in runs)
        {
            var today = await DailyLoss.ReadAsync(db, lotSizes, r.RunId, now, cancellationToken);
            items.Add(new
            {
                runId = r.RunId,
                strategy = r.StrategyName,
                name = StrategyNames.Display(r.StrategyName),
                account = r.UserName,
                netToday = Money(today.Net),
                chargesToday = Money(today.Charges),
                wholeRun = today.WholeRun ? true : (bool?)null,
                maxDailyLoss = Money(limits.MaxDailyLoss),
                roomLeft = Money(today.Net - limits.MaxDailyLoss),
                ordersRefused = today.Net < limits.MaxDailyLoss,
                rules = GatewayDeskParts.Rules(r.Risk),
            });
        }

        return new DataGatewayAnswer
        {
            Dataset = "risk",
            AsOfIst = Ist(now),
            Source = "the order gate's own state and readers: the kill switch, the risk limits (system settings over appsettings), "
                     + "and each live run's net today by the gate's daily-loss reader",
            Query = new { date = Date(day), account },
            Rows = items.Count,
            Note = "Rupees. maxDailyLoss is per run and per IST day, after charges (a negative number): once a run's netToday is below it, the gate "
                   + "refuses that run's new orders (ordersRefused). roomLeft = netToday − maxDailyLoss. netToday counts only today's part of a leg "
                   + "carried in from an earlier day, so it can differ from the run's whole net on /api/data/live-runs. rules are the run's configured exits; "
                   + "the trail's peak and the profit lock's best so far live in the risk guard's memory and are not shown. 0 for a run cap means no cap.",
            Data = new
            {
                killSwitch = GatewayDeskParts.KillSwitch(killSwitch),
                limits = new
                {
                    maxDailyLoss = Money(limits.MaxDailyLoss),
                    maxDailyLossIs = "per run, per IST day, after charges",
                    maxOrdersPerMinute = limits.MaxOrdersPerMinute,
                    maxConcurrentRuns = limits.MaxConcurrentRuns,
                    maxRunsPerUser = limits.MaxRunsPerUser,
                    changedIst = Ist(limits.UpdatedUtc),
                },
                runsOpen = new
                {
                    live = live.Count,
                    cap = limits.MaxConcurrentRuns == 0 ? null : (int?)limits.MaxConcurrentRuns,
                    capPerAccount = limits.MaxRunsPerUser == 0 ? null : (int?)limits.MaxRunsPerUser,
                },
            },
            Items = items,
        };
    }
}
