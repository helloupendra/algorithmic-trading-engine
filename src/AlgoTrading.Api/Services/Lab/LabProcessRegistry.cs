// src/AlgoTrading.Api/Services/Lab/LabProcessRegistry.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace AlgoTrading.Api.Services.Lab;

/// <summary>A lab runner process the API launched.</summary>
public sealed class RunningLabRun
{
    public RunningLabRun(long runId, long userId, Process process, DateTime startedUtc)
    {
        RunId = runId;
        UserId = userId;
        Process = process;
        StartedUtc = startedUtc;
    }

    public long RunId { get; }

    public long UserId { get; }

    public Process Process { get; }

    public DateTime StartedUtc { get; }

    /// <summary>Captured when it is registered, so it stays readable after the process exits.</summary>
    public int ProcessId { get; internal set; }

    /// <summary>Last stdout line: "[RUNNER] stopping: SIGTERM" tells a signalled exit from a silent one.</summary>
    public string? LastStdoutLine { get; internal set; }

    /// <summary>Last stderr line: the reason a runner that died without a verdict gives.</summary>
    public string? LastStderrLine { get; internal set; }

    /// <summary>The exit monitor, so a deliberate stop can let it settle before the process is disposed.</summary>
    internal Task? ExitMonitor { get; set; }

    /// <summary>Completed once whoever owns the stop has finished; a second stopper waits on it.</summary>
    internal readonly TaskCompletionSource<bool> StopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 0 = running, 1 = a stop (from the console, or the runner's own exit) has been claimed.
    private int _stopState;

    public bool StopRequested => Volatile.Read(ref _stopState) != 0;

    /// <summary>Exactly one caller (a Stop racing the exit monitor) gets true and closes the run.</summary>
    internal bool TryClaimStop() => Interlocked.CompareExchange(ref _stopState, 1, 0) == 0;
}

/// <summary>
/// The lab runner processes the API launched, keyed by run id, and the gate that lets one start at a time.
/// </summary>
/// <remarks>
/// Built as <see cref="BacktestProcessRegistry"/> is: output drained through OutputDataReceived and
/// ErrorDataReceived (an unread pipe blocks the Python process on its next print), and an exit monitor that
/// closes the run when the runner dies on its own. Lost on an API restart; the database carries what has to
/// survive, and <see cref="LabStartupReconciler"/> closes what the restart left open.
/// <para>
/// The queue is the database's own: Pending rows, oldest first. <see cref="StartGate"/> serialises every
/// attempt to start the next one, so two requests finishing at once cannot both start a run.
/// </para>
/// </remarks>
public sealed class LabProcessRegistry
{
    /// <summary>Lab runs at once on the box: one. A run takes a core for minutes, and the box has four and a live desk.</summary>
    public const int MaxRunning = 1;

    private readonly ConcurrentDictionary<long, RunningLabRun> _running = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<LabProcessRegistry> _logger;

    public LabProcessRegistry(IServiceScopeFactory scopeFactory, ILogger<LabProcessRegistry> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>Held while the next queued run is chosen and launched.</summary>
    public SemaphoreSlim StartGate { get; } = new(1, 1);

    public int Count => _running.Count;

    public bool Contains(long runId) => _running.ContainsKey(runId);

    public RunningLabRun? Get(long runId) => _running.TryGetValue(runId, out var entry) ? entry : null;

    public IReadOnlyList<RunningLabRun> List() => _running.Values.OrderBy(x => x.StartedUtc).ToList();

    public bool Remove(long runId) => _running.TryRemove(runId, out _);

    /// <summary>
    /// Registers a freshly started runner: drains its stdout and stderr into the API's log and watches for its
    /// exit. False when the run is already registered (nothing is wired then).
    /// </summary>
    public bool TryAdd(RunningLabRun entry)
    {
        if (!_running.TryAdd(entry.RunId, entry)) return false;

        var process = entry.Process;
        try
        {
            entry.ProcessId = process.Id;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the process id of lab run {RunId}.", entry.RunId);
        }

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            entry.LastStdoutLine = e.Data;
            _logger.LogInformation("[lab:{RunId}] {Line}", entry.RunId, e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (e.Data.Trim().Length > 0) entry.LastStderrLine = e.Data;
            _logger.LogWarning("[lab:{RunId}:err] {Line}", entry.RunId, e.Data);
        };

        try
        {
            if (process.StartInfo.RedirectStandardOutput) process.BeginOutputReadLine();
            if (process.StartInfo.RedirectStandardError) process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start draining the output of lab run {RunId}.", entry.RunId);
        }

        _logger.LogInformation("Lab runner started for run {RunId} (pid {Pid}).", entry.RunId,
            entry.ProcessId.ToString(CultureInfo.InvariantCulture));

        entry.ExitMonitor = Task.Run(() => MonitorExitAsync(entry));
        return true;
    }

    private async Task MonitorExitAsync(RunningLabRun entry)
    {
        int exitCode = -1;
        try
        {
            await entry.Process.WaitForExitAsync();
            exitCode = entry.Process.ExitCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The exit monitor of lab run {RunId} failed.", entry.RunId);
        }

        _logger.LogInformation("Lab runner of run {RunId} exited with code {ExitCode}.", entry.RunId, exitCode);

        // A deliberate stop owns the bookkeeping and disposes the process once it is done.
        if (!entry.TryClaimStop()) return;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var control = scope.ServiceProvider.GetRequiredService<LabRunControl>();
            await control.HandleExitAsync(entry, exitCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not close lab run {RunId} after its runner exited.", entry.RunId);

            // Never leave the registry pointing at a dead process.
            Remove(entry.RunId);
            entry.StopCompletion.TrySetResult(true);
            try { entry.Process.Dispose(); } catch { /* already gone */ }
        }
    }
}
