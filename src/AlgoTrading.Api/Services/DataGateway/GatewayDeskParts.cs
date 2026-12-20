using System.Text.RegularExpressions;
using AlgoTrading.Api.Controllers;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Application.Providers;
using AlgoTrading.Contracts.Strategies;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using static AlgoTrading.Api.Services.DataGateway.DataGatewayFormat;

namespace AlgoTrading.Api.Services.DataGateway;

/// <summary>
/// What the desk endpoints (<c>desk</c>, <c>live-runs</c>, <c>positions</c>, <c>incidents</c>, <c>risk</c>) share:
/// free text made safe to hand out, the kill switch, the feeds' freshness and a run's risk rules.
/// </summary>
internal static partial class GatewayDeskParts
{
    /// <summary>
    /// Free text a person or a watchman wrote (an incident's summary, the kill switch's reason), with every
    /// secret-shaped part (<see cref="IncidentRedaction"/>) and every IPv4 address masked, cut to <paramref name="max"/>.
    /// </summary>
    public static string? Clean(string? text, int max)
    {
        try
        {
            return Text(Address().Replace(IncidentRedaction.Mask(text), "…"), max);
        }
        catch (RegexMatchTimeoutException)
        {
            return "[hidden: this text could not be checked for secrets]";
        }
    }

    /// <summary>The kill switch as the gateway states it: on or off, since when, by whom (a user name) and why.</summary>
    public static object KillSwitch(KillSwitchState state) => new
    {
        on = state.IsActive,
        changedIst = Ist(state.UpdatedUtc),
        by = Text(state.UpdatedBy, 60),
        reason = Clean(state.Reason, 160),
        means = state.IsActive ? "every new order is refused until an admin turns it off" : "orders are not held by the kill switch",
    };

    /// <summary>
    /// The live feeds' heartbeats of the last <see cref="GatewayServer.FeedWindow"/>, replays left out: whether each is
    /// running (<see cref="ProviderUsageRules.HeartbeatHealthy"/>, the console's rule) and how old its last beat is.
    /// </summary>
    public static async Task<object> FeedsAsync(TradingDbContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var since = nowUtc - GatewayServer.FeedWindow;
        var beats = (await db.LiveIngestorStatuses.AsNoTracking()
                .Where(s => s.LastHeartbeatUtc >= since)
                .OrderByDescending(s => s.LastHeartbeatUtc)
                .Take(10)
                .Select(s => new { s.SourceName, s.Status, s.LastHeartbeatUtc, s.CurrentSubscribedSymbolsJson })
                .ToListAsync(cancellationToken))
            .Where(b => !ProviderUsageRules.IsRecapSourceName(b.SourceName))
            .Select(b =>
            {
                var last = DateTime.SpecifyKind(b.LastHeartbeatUtc, DateTimeKind.Utc);
                var beat = new UsageHeartbeat(b.SourceName, b.Status, last, GatewayServer.Symbols(b.CurrentSubscribedSymbolsJson), false, null);
                return new
                {
                    source = b.SourceName,
                    running = ProviderUsageRules.HeartbeatHealthy(beat, nowUtc),
                    lastHeartbeatIst = Ist(last),
                    heartbeatAgeSeconds = (long)Math.Max(0, (nowUtc - last).TotalSeconds),
                };
            })
            .ToList();

        return new
        {
            running = beats.Count(b => b.running),
            stale = beats.Count(b => !b.running),
            feeds = beats,
            note = beats.Count == 0
                ? $"No live feed has written a heartbeat in the last {GatewayServer.FeedWindow.TotalDays:0} days: prices and marks are not fresh."
                : "Marks and prices are as fresh as the running feeds; a stale feed's symbols keep their last price.",
        };
    }

    /// <summary>A run's configured risk rules, the levels that set none left out; null when it has none.</summary>
    public static object? Rules(RiskRulesDto? risk)
    {
        if (risk is null || !risk.HasAnyRule) return null;
        var o = risk.Overall is { HasAnyRule: true } overall ? overall : null;
        var g = risk.Group is { HasAnyRule: true } group ? group : null;
        var l = risk.Leg is { HasAnyRule: true } leg ? leg : null;
        return new
        {
            overall = o is null
                ? null
                : new
                {
                    stopLoss = Money(o.StopLoss),
                    target = Money(o.Target),
                    trailStopLoss = Money(o.TrailStopLoss),
                    trailTrigger = Money(o.TrailTrigger),
                    scope = RiskScopes.Normalize(o.Scope),
                    lockSteps = o.LockSteps is { Count: > 0 } steps ? steps.Select(s => new { at = Money(s.At), keep = Money(s.Keep) }).ToList() : null,
                },
            group = g is null
                ? null
                : new { stopLoss = Money(g.StopLoss), target = Money(g.Target), trailStopLoss = Money(g.TrailStopLoss), trailTrigger = Money(g.TrailTrigger) },
            leg = l is null
                ? null
                : new
                {
                    stopLossPoints = Money(l.StopLossPoints),
                    targetPoints = Money(l.TargetPoints),
                    stopLossPercent = Percent(l.StopLossPercent),
                    targetPercent = Percent(l.TargetPercent),
                    trailStopLossPoints = Money(l.TrailStopLossPoints),
                    trailStopLossPercent = Percent(l.TrailStopLossPercent),
                    trailTriggerPoints = Money(l.TrailTriggerPoints),
                    trailTriggerPercent = Percent(l.TrailTriggerPercent),
                },
        };
    }

    /// <summary>Whether a run is the manual orders' book rather than a strategy's run.</summary>
    public static bool IsManualBook(string strategy) => strategy == ManualOrdersController.BookStrategyName;

    /// <summary>An IPv4 address, as the server answer's test looks for one.</summary>
    [GeneratedRegex(@"(?<![\d.])((25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Address();
}
