using AlgoTrading.Api.Services.Today;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// <c>GET api/data/desk</c>: the desk today in one answer: the markets' sessions, each account's P&amp;L with the
/// headline, the kill switch, the feeds' freshness and the open incidents by severity.
/// </summary>
/// <remarks>
/// The figures are the console's Today page's own (<see cref="TodayBuilder.TradingAsync(DateOnly, CancellationToken)"/>):
/// no P&amp;L is figured here. Accounts are named by user name only.
/// </remarks>
public sealed class GatewayDesk(TradingDbContext db, TodayBuilder today, IRiskManagementService risk)
{
    public const string Source = "the console's Today page (live runs, recaps left out), the kill switch, the feeds' heartbeats and Sentinel's incidents";

    public async Task<DataGatewayAnswer> ReadAsync(DataGatewayQuery query, CancellationToken cancellationToken)
    {
        query.Only();
        var now = query.NowUtc;
        var day = query.Today;

        var trading = await today.TradingAsync(day, cancellationToken);
        var markets = today.Markets(now);
        var killSwitch = await risk.GetKillSwitchStateAsync(cancellationToken);
        var feeds = await GatewayDeskParts.FeedsAsync(db, now, cancellationToken);
        var severities = await db.Incidents.AsNoTracking()
            .Where(i => IncidentStatus.Live.Contains(i.Status))
            .GroupBy(i => i.Severity)
            .Select(g => new { Severity = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var accounts = trading.Accounts.Select(a => new
        {
            account = a.UserName,
            netPnl = Money(a.Net),
            realizedNet = Money(a.RealizedNet),
            unrealized = Money(a.Unrealized),
            charges = Money(a.Charges),
            runsLive = a.RunsLive,
            runsStopped = a.RunsStopped,
            openLegs = a.OpenLegs,
        }).ToList();

        int Count(string severity) => severities.FirstOrDefault(s => s.Severity == severity)?.Count ?? 0;
        return new DataGatewayAnswer
        {
            Dataset = "desk",
            AsOfIst = Ist(now),
            Source = Source,
            Query = new { date = Date(day) },
            Rows = accounts.Count,
            Note = "Rupees, as on the console's Today page: netPnl = realizedNet (realized − charges) + unrealized (open legs at the latest live "
                   + "quote, or the engine's last mark without one); a run carried in from an earlier day counts whole, so netPnl is not the change "
                   + "since midnight. data.feeds says whether the feeds behind the quotes are running; /api/data/positions gives each open leg's "
                   + "price and when it was taken. Accounts worst first.",
            Summary = new
            {
                date = Date(day),
                netPnl = Money(trading.Accounts.Sum(a => a.Net)),
                realizedNet = Money(trading.Accounts.Sum(a => a.RealizedNet)),
                unrealized = Money(trading.Accounts.Sum(a => a.Unrealized)),
                charges = Money(trading.Accounts.Sum(a => a.Charges)),
                accounts = trading.Accounts.Count,
                runsLive = trading.Accounts.Sum(a => a.RunsLive),
                runsStopped = trading.Accounts.Sum(a => a.RunsStopped),
                openLegs = trading.Accounts.Sum(a => a.OpenLegs),
                recapsToday = trading.RecapsToday,
            },
            Data = new
            {
                markets = markets.Select(m => new { exchange = m.Exchange, state = m.State, opensIst = Ist(m.OpensUtc), closesIst = Ist(m.ClosesUtc) }).ToList(),
                killSwitch = GatewayDeskParts.KillSwitch(killSwitch),
                feeds,
                incidents = new
                {
                    open = severities.Sum(s => s.Count),
                    critical = Count(IncidentSeverity.Critical),
                    high = Count(IncidentSeverity.High),
                    medium = Count(IncidentSeverity.Medium),
                    low = Count(IncidentSeverity.Low),
                },
            },
            Items = accounts,
        };
    }
}
