using AlgoTrading.Api.Controllers;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services;

/// <summary>Serializes the global stop with strategy starts and switch releases.</summary>
public sealed class KillSwitchControl(
    IRiskManagementService risk,
    IPaperTradingService paper,
    StrategyRunControl runs,
    StrategyProcessRegistry registry,
    TradingDbContext db,
    LiveTrading.LiveTradeLog? liveLog = null,
    LiveTrading.LiveTradingClock? live = null,
    ILogger<KillSwitchControl>? logger = null)
{
    /// <param name="OpenPositions">Paper positions still open.</param>
    /// <param name="LivePositions">Real positions still open at the broker by the desk's live record, in words.</param>
    public sealed record Result(int StoppedRuns, long[] RemainingRuns, int OpenPositions, string[] LivePositions)
    {
        public bool Complete => RemainingRuns.Length == 0 && OpenPositions == 0 && LivePositions.Length == 0;

        /// <summary>What is not closed, in words; the real positions first. Empty when all is.</summary>
        public string Left => string.Join(" ", new[]
        {
            LivePositions.Length > 0 ? $"REAL POSITIONS OPEN at Upstox: {string.Join("; ", LivePositions)}. The desk goes on selling them; check Upstox." : null,
            OpenPositions > 0 ? $"{OpenPositions} paper position(s) are still open." : null,
            RemainingRuns.Length > 0 ? $"Runs not stopped: {string.Join(", ", RemainingRuns.Select(x => $"#{x}"))}." : null,
        }.Where(x => x is not null));
    }

    /// <summary>How long the answer waits for the live exits: a sale at the bid takes seconds, one try 10 s.</summary>
    public TimeSpan LiveWait { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The waits before the paper positions still open are tried again.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    public async Task<Result> ActivateAsync(string? actor, string? reason, CancellationToken cancellationToken)
    {
        await registry.StartGate.WaitAsync(cancellationToken);
        try
        {
            await risk.ActivateKillSwitchAsync(actor, reason, cancellationToken);
            // The live log says it first: the closes it causes follow in the same log.
            if (liveLog is not null) await liveLog.KillSwitchAsync(true, actor, reason);
            // Once persisted, finishing the stop must outlive a disconnected browser.
            return await StopAsync(actor ?? "admin", LiveWait);
        }
        finally { registry.StartGate.Release(); }
    }

    public async Task DeactivateAsync(string? actor, string? reason, CancellationToken cancellationToken)
    {
        await registry.StartGate.WaitAsync(cancellationToken);
        try
        {
            await risk.DeactivateKillSwitchAsync(actor, reason, cancellationToken);
            if (liveLog is not null) await liveLog.KillSwitchAsync(false, actor, reason);
        }
        finally { registry.StartGate.Release(); }
    }

    /// <summary>Finish a persisted stop after an interrupted API lifetime without changing its audit attribution.</summary>
    public async Task<Result?> ResumeAsync(CancellationToken cancellationToken)
    {
        await registry.StartGate.WaitAsync(cancellationToken);
        try
        {
            var state = await risk.GetKillSwitchStateAsync(cancellationToken);
            // At startup nothing waits for the live exits: the clock sends them once the API is up.
            return state.IsActive ? await StopAsync(state.UpdatedBy ?? "kill-switch", TimeSpan.Zero) : null;
        }
        finally { registry.StartGate.Release(); }
    }

    /// <summary>
    /// Every step runs whatever became of the one before, and the answer is what
    /// the records show open at the end, never that the steps ran.
    /// </summary>
    private async Task<Result> StopAsync(string actor, TimeSpan liveWait)
    {
        const string reason = "Global kill switch activated";
        live?.Wake();                                            // the real positions wait for no runner and no paper close
        int stopped = await runs.StopAllAsync(reason, flatten: true, by: actor, CancellationToken.None);
        // The registry may have missed a surviving runner. Verify its recorded PID
        // before adopting/stopping it; an unverifiable process remains a visible failure.
        await StepAsync("the runs left by a restart", async () => stopped += (await runs.ReconcileOrphanedRunsAsync(CancellationToken.None)).Closed);
        stopped += await runs.StopAllAsync(reason, flatten: true, by: actor, CancellationToken.None);
        // Also square off manual books and any positions left by a failed run stop.
        for (int pass = 0; pass <= RetryDelays.Count; pass++)
        {
            if (pass > 0) await Task.Delay(RetryDelays[pass - 1]);
            await StepAsync("the open positions", () => paper.FlattenAllPositionsAsync(CancellationToken.None));
            if (!await db.PaperPositions.AnyAsync(x => x.Status == "Open", CancellationToken.None)) break;
        }

        await StepAsync("the unfinished stops", async () => stopped += await runs.RetryUnfinishedStopsAsync(all: true));

        // Read before the live wait: these do not change while it waits.
        var openRows = await db.SimulationRuns.AsNoTracking()
            .Where(x => x.Mode == StrategyRunControl.LivePaperMode
                && (x.Status == StrategyRunControl.RunStatusRunning || x.Status == StrategyRunControl.RunStatusStopping)
                && x.StrategyName != ManualOrdersController.BookStrategyName)
            .Select(x => x.Id).ToListAsync(CancellationToken.None);
        var remaining = openRows.Concat(registry.List().Select(x => x.RunId)).Distinct().Order().ToArray();
        int positions = await db.PaperPositions.CountAsync(x => x.Status == "Open", CancellationToken.None);
        return new Result(stopped, remaining, positions, await LiveStillOpenAsync(liveWait));
    }

    private async Task StepAsync(string what, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Kill switch: {What} could not all be closed; going on with the rest.", what);
        }
    }

    /// <summary>
    /// The real positions the live record still has open. While the switch is on
    /// the live clock sells every one of them, with or without its paper close;
    /// it is given a moment to finish before the answer.
    /// </summary>
    private async Task<string[]> LiveStillOpenAsync(TimeSpan wait)
    {
        live?.Wake();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var open = await db.LivePositions.AsNoTracking()
                .Where(x => x.Mode == LiveTrading.UpstoxVenue.ModeName && x.Status == "Open" && x.Quantity > 0)
                .OrderBy(x => x.Id).ToListAsync(CancellationToken.None);
            if (open.Count == 0) return [];
            if (clock.Elapsed < wait)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                continue;
            }

            var names = open.Select(x => $"{x.Quantity} units of {x.Symbol} ({Domain.Constants.StrategyNames.Display(x.StrategyName)})").ToArray();
            if (liveLog is not null)
            {
                await liveLog.WriteAsync(new Domain.Entities.LiveTradeEvent
                {
                    Kind = Domain.Entities.LiveTradeEventKinds.Problem,
                    Severity = Domain.Entities.LiveTradeSeverity.Error,
                    Mode = LiveTrading.UpstoxVenue.ModeName,
                    Message = $"The kill switch is on and {names.Length} real position(s) are still open: {string.Join("; ", names)}. The desk goes on selling them; check Upstox.",
                });
            }

            return names;
        }
    }
}
