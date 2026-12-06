// src/AlgoTrading.Api/Services/Lab/LabRunControl.cs
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>What a runner report did.</summary>
public enum LabReportOutcome
{
    Recorded,
    NotFound,

    /// <summary>The run is not Running (still queued, or already ended): the report changes nothing.</summary>
    NotRunning,
}

/// <param name="Status">The run's status after the call; null when there is no such run.</param>
public sealed record LabReportResult(LabReportOutcome Outcome, string? Status);

/// <summary>What a Stop did.</summary>
public enum LabStopOutcome
{
    Stopped,
    NotFound,

    /// <summary>The run had already ended; nothing to stop.</summary>
    NotOpen,
}

/// <param name="Status">The run's status after the call: Stopped, or the verdict a runner gave first.</param>
public sealed record LabStopResult(LabStopOutcome Outcome, string? Status);

/// <param name="Failed">Open runs closed as Failed: queued ones, and running ones whose runner is gone.</param>
/// <param name="LeftOpen">Running ones whose stored runner is still alive (or cannot be told either way): left to finish.</param>
public sealed record LabReconcileResult(int Failed, int LeftOpen);

/// <summary>
/// Every change of a lab run's status, from every trigger: the queue starting it, the runner's reports, a Stop
/// from the console, the runner's own exit and an API restart.
/// </summary>
/// <remarks>
/// <para>
/// Pending → Running when its turn comes; Running → Completed (the runner sent its result), Failed (it said why,
/// or died without a verdict) or Stopped (from the console). Pending → Stopped when it is stopped before its turn.
/// A run that ended stays as it ended: a late report, or a Stop that lands after the result, changes nothing.
/// </para>
/// <para>
/// One run at a time, on the whole box: the next Pending run starts only while no run is Running. The database
/// decides, not the registry, so a runner that outlived an API restart still holds the queue until it reports.
/// Every way a run ends asks the queue for the next one.
/// </para>
/// </remarks>
public sealed class LabRunControl
{
    public const string RestartReason = "API restarted while the run was going";

    /// <summary>What the runner prints right before it exits on SIGTERM/SIGINT, as the backtest runner does.</summary>
    public const string RunnerSignalMarker = BacktestRunControl.RunnerSignalMarker;

    private static readonly TimeSpan MonitorSettleTimeout = TimeSpan.FromSeconds(2);

    private readonly TradingDbContext _db;
    private readonly LabProcessRegistry _registry;
    private readonly ILabRunnerLauncher _launcher;
    private readonly IProcessProbe _probe;
    private readonly ILogger<LabRunControl> _logger;

    public LabRunControl(
        TradingDbContext db,
        LabProcessRegistry registry,
        ILabRunnerLauncher launcher,
        IProcessProbe probe,
        ILogger<LabRunControl> logger)
    {
        _db = db;
        _registry = registry;
        _launcher = launcher;
        _probe = probe;
        _logger = logger;
    }

    // ------------------------------------------------------------------
    // The queue
    // ------------------------------------------------------------------

    /// <summary>
    /// Starts the oldest Pending run when no run is Running. A run whose runner cannot be launched is Failed with
    /// the reason, and the one after it is tried.
    /// </summary>
    public async Task StartNextAsync()
    {
        await _registry.StartGate.WaitAsync();
        try
        {
            while (true)
            {
                if (await IsAnyRunningAsync()) return;

                var next = await _db.LabRuns
                    .Where(x => x.Status == LabRunStatus.Pending)
                    .OrderBy(x => x.Id)
                    .FirstOrDefaultAsync();
                if (next is null) return;

                if (await TryLaunchAsync(next)) return;
            }
        }
        finally
        {
            _registry.StartGate.Release();
        }
    }

    /// <summary>
    /// True when a run holds the box. A Running row with no runner of ours behind it, whose stored runner is
    /// known to be gone, is failed here rather than holding the queue until the next restart.
    /// </summary>
    private async Task<bool> IsAnyRunningAsync()
    {
        var running = await _db.LabRuns.Where(x => x.Status == LabRunStatus.Running).ToListAsync();
        foreach (var run in running)
        {
            if (_registry.Contains(run.Id)) return true;
            if (ProbeRunner(run) != ProcessProbe.Outcome.Dead) return true;

            await CloseAsync(run, LabRunStatus.Failed, "The runner process is gone and never reported a result.",
                error: "The runner process is gone and never reported a result.");
        }

        return false;
    }

    private async Task<bool> TryLaunchAsync(LabRun run)
    {
        // Running before the process exists: a runner that fails at once and posts
        // /fail must find its run Running, or its verdict would be refused.
        run.Status = LabRunStatus.Running;
        run.StartedUtc = DateTime.UtcNow;
        run.Progress = 0;
        run.Message = "Starting the runner";
        await _db.SaveChangesAsync();

        System.Diagnostics.Process process;
        try
        {
            process = _launcher.Start(run.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start the runner of lab run {RunId}.", run.Id);
            await CloseAsync(run, LabRunStatus.Failed, "The runner could not be started.", $"The runner could not be started: {ex.Message}");
            return false;
        }

        var entry = new RunningLabRun(run.Id, run.UserId, process, DateTime.UtcNow);
        if (!_registry.TryAdd(entry))
        {
            // Cannot happen while the gate is held; never leave a second runner going.
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            process.Dispose();
            await CloseAsync(run, LabRunStatus.Failed, "The run was already registered.", "The run was already registered.");
            return false;
        }

        // Only the pid is written: a /fail that landed meanwhile keeps its status.
        run.ProcessId = entry.ProcessId;
        await _db.SaveChangesAsync();

        _logger.LogInformation("Lab run {RunId} ({Name}) started, pid {Pid}.", run.Id, run.Name, entry.ProcessId);
        return true;
    }

    // ------------------------------------------------------------------
    // What the runner reports
    // ------------------------------------------------------------------

    /// <summary>The runner's progress: 0–100 and its current line. Only a Running run takes it.</summary>
    public async Task<LabReportResult> ReportProgressAsync(long runId, int progress, string? message)
    {
        var run = await _db.LabRuns.FirstOrDefaultAsync(x => x.Id == runId);
        if (run is null) return new LabReportResult(LabReportOutcome.NotFound, null);
        if (run.Status != LabRunStatus.Running) return new LabReportResult(LabReportOutcome.NotRunning, run.Status);

        run.Progress = Math.Clamp(progress, 0, 100);
        if (message is not null) run.Message = message;
        await _db.SaveChangesAsync();
        return new LabReportResult(LabReportOutcome.Recorded, run.Status);
    }

    /// <summary>The runner's result: the run is Completed with its report, and the next queued run may start.</summary>
    public async Task<LabReportResult> CompleteAsync(long runId, string resultJson)
    {
        var run = await _db.LabRuns.FirstOrDefaultAsync(x => x.Id == runId);
        if (run is null) return new LabReportResult(LabReportOutcome.NotFound, null);
        if (run.Status != LabRunStatus.Running) return new LabReportResult(LabReportOutcome.NotRunning, run.Status);

        run.ResultJson = resultJson;
        run.Progress = 100;
        run.Error = null;
        await CloseAsync(run, LabRunStatus.Completed, "Completed", error: null);

        await StartNextAsync();
        return new LabReportResult(LabReportOutcome.Recorded, run.Status);
    }

    /// <summary>The runner's own failure: the run is Failed with its reason, and the next queued run may start.</summary>
    public async Task<LabReportResult> FailAsync(long runId, string error)
    {
        var run = await _db.LabRuns.FirstOrDefaultAsync(x => x.Id == runId);
        if (run is null) return new LabReportResult(LabReportOutcome.NotFound, null);
        if (run.Status != LabRunStatus.Running) return new LabReportResult(LabReportOutcome.NotRunning, run.Status);

        await CloseAsync(run, LabRunStatus.Failed, "Failed", error);

        await StartNextAsync();
        return new LabReportResult(LabReportOutcome.Recorded, run.Status);
    }

    // ------------------------------------------------------------------
    // Stop, exit, restart
    // ------------------------------------------------------------------

    /// <summary>
    /// Stops a run: its runner is sent SIGTERM, then killed, and the run is Stopped. A queued run is Stopped
    /// without ever starting. A run whose runner already gave its verdict keeps it.
    /// </summary>
    /// <remarks>
    /// The request's cancellation is deliberately not taken: a client that hangs up once the stop is claimed must
    /// not leave the run half-stopped. A run with no runner registered is decided under the start gate, so a
    /// Stop can never land between the queue marking a run Running and its runner being registered, and leave a
    /// runner going for a run that reads Stopped.
    /// </remarks>
    public async Task<LabStopResult> StopAsync(long runId, string by)
    {
        RunningLabRun? entry;
        LabStopResult? untracked = null;

        await _registry.StartGate.WaitAsync();
        try
        {
            entry = _registry.Get(runId);
            if (entry is null) untracked = await StopUnregisteredAsync(runId, by);
        }
        finally
        {
            _registry.StartGate.Release();
        }

        if (untracked is not null)
        {
            if (untracked.Outcome == LabStopOutcome.Stopped) await StartNextAsync();
            return untracked;
        }

        if (!entry!.TryClaimStop())
        {
            // The runner is exiting by itself and its close is under way: wait for it.
            await entry.StopCompletion.Task;
            return new LabStopResult(LabStopOutcome.Stopped, await StatusOfAsync(runId));
        }

        var status = await FinishAsync(entry, exitCode: null, by);
        await StartNextAsync();
        return new LabStopResult(LabStopOutcome.Stopped, status);
    }

    /// <summary>Stops a run no runner of ours is registered for: a queued one, or one whose runner is not our child.</summary>
    private async Task<LabStopResult> StopUnregisteredAsync(long runId, string by)
    {
        var run = await _db.LabRuns.FirstOrDefaultAsync(x => x.Id == runId);
        if (run is null) return new LabStopResult(LabStopOutcome.NotFound, null);
        await _db.Entry(run).ReloadAsync();
        if (!LabRunStatus.IsOpen(run.Status)) return new LabStopResult(LabStopOutcome.NotOpen, run.Status);

        if (run.Status == LabRunStatus.Pending)
        {
            await CloseAsync(run, LabRunStatus.Stopped, $"Stopped by {by} before it started", error: null);
            return new LabStopResult(LabStopOutcome.Stopped, run.Status);
        }

        // Running with no runner of ours: one that outlived an API restart, or one whose process is gone.
        await StopUntrackedRunnerAsync(run);
        await CloseAsync(run, LabRunStatus.Stopped, $"Stopped by {by}", error: null);
        return new LabStopResult(LabStopOutcome.Stopped, run.Status);
    }

    /// <summary>
    /// Called by the exit monitor once it has claimed the stop of a runner that exited by itself. A run the
    /// runner already closed keeps its verdict. One still open was cut short: Stopped when the runner logged a
    /// signal on its way out, otherwise Failed with its last stderr line.
    /// </summary>
    public async Task HandleExitAsync(RunningLabRun entry, int exitCode)
    {
        await FinishAsync(entry, exitCode, by: "runner");
        await StartNextAsync();
    }

    /// <summary>Deletes a run that is not open (stop it first). False when there is no such run.</summary>
    public async Task<bool> DeleteAsync(long runId)
    {
        var run = await _db.LabRuns.FirstOrDefaultAsync(x => x.Id == runId);
        if (run is null) return false;
        if (LabRunStatus.IsOpen(run.Status))
            throw new InvalidOperationException($"Lab run {runId} is {run.Status}; stop it before deleting it.");

        _db.LabRuns.Remove(run);
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Once at startup: every run the previous API process left Pending, or Running with its runner gone, is
    /// Failed with <paramref name="reason"/>. A runner still alive is left to report its own verdict.
    /// </summary>
    public async Task<LabReconcileResult> ReconcileAtStartupAsync(string reason, CancellationToken cancellationToken = default)
    {
        var open = await _db.LabRuns
            .Where(x => x.Status == LabRunStatus.Pending || x.Status == LabRunStatus.Running)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);

        int failed = 0, leftOpen = 0;
        foreach (var run in open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_registry.Contains(run.Id)) continue;

            if (run.Status == LabRunStatus.Running && ProbeRunner(run) != ProcessProbe.Outcome.Dead)
            {
                _logger.LogWarning("Lab run {RunId} is Running and its runner (pid {Pid}) is still alive after the restart; it is left to report its own result.",
                    run.Id, run.ProcessId);
                leftOpen++;
                continue;
            }

            await CloseAsync(run, LabRunStatus.Failed, reason, reason);
            failed++;
        }

        return new LabReconcileResult(failed, leftOpen);
    }

    // ------------------------------------------------------------------
    // Plumbing
    // ------------------------------------------------------------------

    /// <summary>
    /// The one close of a registered runner, run only by whoever won the claim: stop the process when it is a
    /// Stop, set the run's final status when it is still open, then drop the registry entry and the process —
    /// whatever fails on the way. Returns the run's status afterwards.
    /// </summary>
    /// <param name="exitCode">Null for a Stop from the console; the exit code when the runner exited by itself.</param>
    private async Task<string?> FinishAsync(RunningLabRun entry, int? exitCode, string by)
    {
        long runId = entry.RunId;
        bool stop = exitCode is null;
        try
        {
            if (stop)
            {
                try
                {
                    await ProcessTerminator.StopAsync(entry.Process, entry.ProcessId,
                        line => _logger.LogInformation("[lab:{RunId}] {Line}", runId, line), _logger, $"lab run {runId}");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Stopping the runner of lab run {RunId} failed.", runId);
                }
            }

            var run = await _db.LabRuns.FirstOrDefaultAsync(x => x.Id == runId);
            if (run is null)
            {
                _logger.LogWarning("Lab run {RunId} was gone when its runner ended.", runId);
                return null;
            }

            // Reread: the runner's verdict may have landed through another request meanwhile.
            await _db.Entry(run).ReloadAsync();
            if (!LabRunStatus.IsOpen(run.Status))
            {
                _logger.LogInformation("Lab run {RunId} already {Status} when its runner ended; status kept.", runId, run.Status);
                return run.Status;
            }

            var (status, message, error) = stop
                ? (LabRunStatus.Stopped, $"Stopped by {by}", (string?)null)
                : Ending(entry, exitCode!.Value);
            await CloseAsync(run, status, message, error);
            _logger.LogInformation("Lab run {RunId} ended {Status}: {Message}", runId, status, message);
            return run.Status;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Closing lab run {RunId} failed.", runId);
            return null;
        }
        finally
        {
            _registry.Remove(runId);
            await DisposeProcessAsync(entry, stop);
            entry.StopCompletion.TrySetResult(true);
        }
    }

    /// <summary>How a runner that exited without a verdict ended.</summary>
    internal static (string Status, string Message, string? Error) Ending(RunningLabRun entry, int exitCode)
    {
        if (exitCode == 0)
        {
            var line = entry.LastStdoutLine ?? string.Empty;
            int at = line.IndexOf(RunnerSignalMarker, StringComparison.Ordinal);
            if (at >= 0)
            {
                var signal = line[(at + RunnerSignalMarker.Length)..].Trim();
                return (LabRunStatus.Stopped, $"Runner stopped by {(signal.Length > 0 ? signal : "a signal")} before it finished", null);
            }

            const string silent = "The runner exited before reporting a result.";
            return (LabRunStatus.Failed, silent, silent);
        }

        var error = string.IsNullOrWhiteSpace(entry.LastStderrLine)
            ? $"The runner exited with code {exitCode}."
            : entry.LastStderrLine.Trim();
        return (LabRunStatus.Failed, $"Runner exited (code {exitCode})", error);
    }

    private async Task CloseAsync(LabRun run, string status, string message, string? error)
    {
        run.Status = status;
        run.Message = message;
        if (error is not null) run.Error = error;
        run.CompletedUtc ??= DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    /// <summary>Dead when the run has no stored runner, or that pid is gone or now another program.</summary>
    private ProcessProbe.Outcome ProbeRunner(LabRun run)
    {
        if (run.ProcessId is not { } pid) return ProcessProbe.Outcome.Dead;

        var probe = _probe.Probe(pid, LabProcesses.RunnerMarker, run.Id);
        probe.Process?.Dispose();
        return probe.Result;
    }

    /// <summary>A runner that is not our child (it outlived a restart): stopped by pid when it is verified as this run's.</summary>
    private async Task StopUntrackedRunnerAsync(LabRun run)
    {
        if (run.ProcessId is not { } pid) return;

        var probe = _probe.Probe(pid, LabProcesses.RunnerMarker, run.Id);
        if (probe is not { IsAlive: true, Process: { } process }) return;

        using (process)
        {
            await ProcessTerminator.StopAsync(process, pid,
                line => _logger.LogInformation("[lab:{RunId}] {Line}", run.Id, line), _logger, $"lab run {run.Id}", adopted: true);
        }
    }

    private async Task<string?> StatusOfAsync(long runId)
        => await _db.LabRuns.AsNoTracking().Where(x => x.Id == runId).Select(x => x.Status).FirstOrDefaultAsync();

    /// <summary>Releases the process once the exit monitor has seen the exit, so neither touches a disposed handle.</summary>
    private async Task DisposeProcessAsync(RunningLabRun entry, bool stop)
    {
        try
        {
            if (stop && entry.ExitMonitor is { IsCompleted: false } monitor)
                await Task.WhenAny(monitor, Task.Delay(MonitorSettleTimeout));

            entry.Process.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing the runner of lab run {RunId} failed.", entry.RunId);
        }
    }
}
