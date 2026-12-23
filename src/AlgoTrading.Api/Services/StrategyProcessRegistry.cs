// src/AlgoTrading.Api/Services/StrategyProcessRegistry.cs
using AlgoTrading.Contracts.Strategies;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace AlgoTrading.Api.Services;

/// <summary>
/// The mutable, process-lifetime part of a registry entry: output ring buffer,
/// recent signals, trailing-stop peaks, exit monitor and the stop claim. Kept
/// in one object that a <c>with</c> copy of <see cref="RunningStrategy"/>
/// shares by reference, so replacing the entry (e.g. new risk rules) never
/// forks its logs or lets a second stopper claim the same run.
/// </summary>
internal sealed class RunSharedState
{
    public readonly object LogLock = new();
    public readonly Queue<string> Logs = new();
    public readonly object SignalLock = new();
    public readonly List<object> Signals = new();

    /// <summary>Trailing-stop peaks of the run, its groups and its open legs. Never persisted.</summary>
    public readonly RiskTrailState Trail = new();

    public readonly TaskCompletionSource<StrategyRunControl.StopResult> StopCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 0 = running, 1 = a stop (deliberate or runner exit) has been claimed.
    public int StopState;

    public int ProcessId;
    public DateTime? LastLogUtc;
    public string? LastStderrLine;
    public Task? ExitMonitor;

    /// <summary>Reads the runner's log file into <see cref="Logs"/>; null when there is none to read.</summary>
    public RunnerLogTail? OutputTail;

    /// <summary>What the runner's EXIT line said, once it has been read.</summary>
    public RunnerOutputLog.Exit? ExitLine;
}

/// <summary>
/// A strategy runner process the API launched (or adopted after a restart),
/// with the run configuration it runs with and ring buffers of its recent
/// output and signals. The positional part is immutable configuration; a
/// changed rule set produces a <c>with</c> copy that shares the live state.
/// </summary>
public sealed record RunningStrategy(
    int StrategyId,
    string Name,
    Process Process,
    string StartedBy,
    long UserId,
    DateTime StartedUtc,
    long RunId,
    string Underlying,
    string SpotSymbol,
    int Lots,
    RiskRulesDto Risk)
{
    public const int LogCapacity = 300;
    public const int SignalCapacity = 100;

    /// <summary>Overall rupee stop-loss — the shorthand the list view shows.</summary>
    public decimal? StopLoss => Risk.OverallStopLoss;

    /// <summary>Overall rupee target — the shorthand the list view shows.</summary>
    public decimal? Target => Risk.OverallTarget;

    /// <summary>
    /// True when the process was found alive after an API restart and taken
    /// over by pid: it has no stdout/stderr pipes, so its output comes only
    /// from <see cref="OutputLogPath"/>, and its exit code is not known.
    /// </summary>
    public bool Adopted { get; init; }

    /// <summary>
    /// The log the runner keeps of its own output (<see cref="RunnerOutputLog"/>).
    /// When set, the console is read from this file for launched and adopted
    /// runners alike and the pipes only feed the API's own log; when null (a
    /// process that keeps no such file) the console is fed from the pipes.
    /// </summary>
    public string? OutputLogPath { get; init; }

    internal RunSharedState Shared { get; } = new();

    internal object LogLock => Shared.LogLock;
    internal Queue<string> Logs => Shared.Logs;
    internal object SignalLock => Shared.SignalLock;
    internal List<object> Signals => Shared.Signals;

    /// <summary>
    /// Live trailing-stop peaks the risk guard keeps for this run. In memory
    /// only: a run adopted after an API restart starts with empty peaks, so its
    /// trails re-arm from the P&amp;L of the guard's next sweep.
    /// </summary>
    internal RiskTrailState Trail => Shared.Trail;

    /// <summary>Captured at attach time so it stays readable after the process exits.</summary>
    public int ProcessId
    {
        get => Volatile.Read(ref Shared.ProcessId);
        internal set => Volatile.Write(ref Shared.ProcessId, value);
    }

    public DateTime? LastLogUtc
    {
        get { lock (Shared.LogLock) return Shared.LastLogUtc; }
        internal set { lock (Shared.LogLock) Shared.LastLogUtc = value; }
    }

    /// <summary>Last stderr line, for the "Runner exited" reason.</summary>
    public string? LastStderrLine
    {
        get => Volatile.Read(ref Shared.LastStderrLine);
        internal set => Volatile.Write(ref Shared.LastStderrLine, value);
    }

    /// <summary>The exit monitor task, so a deliberate stop can wait for it before disposing the process.</summary>
    internal Task? ExitMonitor
    {
        get => Volatile.Read(ref Shared.ExitMonitor);
        set => Volatile.Write(ref Shared.ExitMonitor, value);
    }

    /// <summary>
    /// Completed (with what the stop came to) once whoever owns the
    /// stop has finished its bookkeeping. Concurrent stoppers await this instead
    /// of flattening a second time.
    /// </summary>
    internal TaskCompletionSource<StrategyRunControl.StopResult> StopCompletion => Shared.StopCompletion;

    /// <summary>
    /// True once a stop has been claimed, whether by StrategyRunControl or by the
    /// exit monitor. Only the claimant does the flatten/persist bookkeeping.
    /// </summary>
    public bool StopRequested => Volatile.Read(ref Shared.StopState) != 0;

    /// <summary>
    /// Atomically claims the stop. Exactly one caller gets <c>true</c>; every
    /// other stopper (UI stop racing the risk guard, market close racing both,
    /// the exit monitor racing any of them) gets <c>false</c> and must wait on
    /// <see cref="StopCompletion"/> rather than flatten again.
    /// </summary>
    internal bool TryClaimStop() => Interlocked.CompareExchange(ref Shared.StopState, 1, 0) == 0;
}

/// <summary>A stop that has not closed every position yet: what is needed to go on with it.</summary>
/// <param name="NextUtc">Not worked again before this.</param>
/// <param name="ToldUtc">When the owner was last told; MinValue when never.</param>
internal sealed record UnfinishedStop(string Reason, string By, string? LastError, DateTime NextUtc, DateTime ToldUtc);

/// <summary>
/// Why and when a run of a strategy ended, kept in memory after the entry is
/// removed so the list can show "Stopped · reason" until it is dismissed or
/// pushed out by newer exits.
/// </summary>
public sealed record LastExit(
    int StrategyId,
    string Name,
    long RunId,
    string Reason,
    DateTime AtUtc,
    string Underlying,
    string SpotSymbol,
    int Lots,
    decimal? StopLoss,
    decimal? Target,
    string StartedBy,
    DateTime StartedUtc,
    RiskRulesDto Risk,
    long UserId = 0);

/// <summary>
/// In-process registry of running strategy processes, keyed by run id
/// (SimulationRun.Id). The same strategy may run on several underlyings at
/// once; each run is its own entry with its own logs, signals and stop claim.
///
/// The registry itself is lost when the API restarts; the pid of every runner
/// is persisted (system_settings) so <see cref="LiveRunStartupReconciler"/>
/// can adopt the ones still alive and close the rest.
/// </summary>
public sealed class StrategyProcessRegistry
{
    /// <summary>
    /// Exits remembered per strategy, account and underlying, newest first.
    /// One strategy on one underlying in one account ends a run or two a day;
    /// ten covers restarts with room to spare, and no other account's day
    /// can use them up.
    /// </summary>
    public const int ExitsPerAccountAndUnderlying = 10;

    /// <summary>How the console line an adopted entry adds begins.</summary>
    public const string AdoptedLogLine = "adopted after API restart";

    /// <summary>How often a runner's log file is read for new lines.</summary>
    public static readonly TimeSpan OutputPollInterval = TimeSpan.FromSeconds(1);

    // Output of runs that already exited, so a run page can still show what the
    // runner printed. Bounded: the newest FinishedLogCapacity runs only. Both
    // structures live under _finishedLock and the order list holds each run id
    // at most once (oldest first), so a redeployed run id — a stopped wizard run
    // can be deployed again under the same SimulationRun.Id — is never evicted
    // by a stale earlier position of itself.
    private const int FinishedLogCapacity = 30;

    private readonly ConcurrentDictionary<long, RunningStrategy> _running = new();
    /// <summary>Where an exit is kept: a strategy's runs in one account on one underlying.</summary>
    private readonly record struct ExitKey(int StrategyId, long UserId, string Underlying);

    private readonly ConcurrentDictionary<ExitKey, List<LastExit>> _lastExits = new();
    private readonly object _finishedLock = new();
    private readonly Dictionary<long, string[]> _finishedLogs = new();
    private readonly LinkedList<long> _finishedOrder = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<StrategyProcessRegistry> _logger;

    public StrategyProcessRegistry(IServiceScopeFactory scopeFactory, ILogger<StrategyProcessRegistry> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// One start at a time, from its duplicate and capacity checks to the
    /// registered runner, so two overlapping POSTs cannot both pass the checks
    /// and both launch. A semaphore rather than <c>lock</c>: the steps in
    /// between await the database (the open-row check, the run row's insert),
    /// and a lock cannot be held across an await.
    /// </summary>
    public SemaphoreSlim StartGate { get; } = new(1, 1);

    /// <summary>
    /// Stops whose runner is gone but whose positions are not all closed, by
    /// run. Taking one out is the claim to work it. In memory only: after a
    /// restart the row, still "Stopping", is found by the startup reconcile.
    /// </summary>
    internal ConcurrentDictionary<long, UnfinishedStop> UnfinishedStops { get; } = new();

    /// <summary>Queues a stop that broke off before it could look at what is open; nobody was told yet.</summary>
    internal void LeaveUnfinished(long runId, string reason, string by, string? lastError) =>
        UnfinishedStops.TryAdd(runId, new UnfinishedStop(reason, by, lastError, DateTime.UtcNow, DateTime.MinValue));

    public int Count => _running.Count;

    public bool Contains(long runId) => _running.ContainsKey(runId);

    /// <summary>
    /// Registers a freshly started process: wires stdout/stderr draining (the
    /// pipes MUST be read or the Python process blocks on its next print), the
    /// reading of its log file into the console, and an exit monitor that
    /// records "Runner exited" when the process dies on its own. An adopted
    /// entry has no pipes; its console comes from the log file alone.
    /// </summary>
    public bool TryAdd(RunningStrategy entry)
    {
        if (!_running.TryAdd(entry.RunId, entry))
        {
            return false;
        }

        // A restarted run id must not serve the previous run's output, and its
        // old place in the eviction order goes with it.
        ForgetFinished(entry.RunId);

        var process = entry.Process;
        try
        {
            entry.ProcessId = process.Id;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read process id for strategy {StrategyId} run {RunId}.", entry.StrategyId, entry.RunId);
        }

        // The runner's own log is the console's one source when there is one:
        // the same lines, on the runner's own clock, before and after an API
        // restart. Seeded now so an adopted runner's morning comes first.
        var tail = entry.OutputLogPath is { } logPath
            ? new RunnerLogTail(logPath, line => OnRunnerLine(entry, line))
            : null;
        entry.Shared.OutputTail = tail;
        tail?.Poll();

        if (entry.Adopted)
        {
            Append(entry, $"{DateTime.UtcNow:HH:mm:ss} | {AdoptedLogLine} (pid {entry.ProcessId}, run {entry.RunId}, {entry.Underlying} x{entry.Lots}) — "
                          + (tail is null ? "output not captured" : $"output continues from {Path.GetFileName(tail.Path)}"));
            if (entry.Risk.HasAnyTrailingRule)
            {
                // The peaks lived in the previous API process; this entry starts
                // with none, so say so rather than let the trail look continuous.
                Append(entry, $"{DateTime.UtcNow:HH:mm:ss} | trailing stops re-arm from the current P&L (peaks were lost with the API restart)");
            }
            tail?.Start(OutputPollInterval);
            entry.ExitMonitor = Task.Run(() => MonitorExitAsync(entry));
            return true;
        }

        // The pipes still feed the API's own log (the Sentinel reads it), and
        // the console only when the runner keeps no file of its own.
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (tail is null) Append(entry, $"{DateTime.UtcNow:HH:mm:ss} | {e.Data}");
            _logger.LogInformation("[strategy:{Name}:{Underlying}] {Line}", entry.Name, entry.Underlying, e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            entry.LastStderrLine = e.Data;
            if (tail is null) Append(entry, $"{DateTime.UtcNow:HH:mm:ss} ! {e.Data}");
            _logger.LogWarning("[strategy:{Name}:{Underlying}:err] {Line}", entry.Name, entry.Underlying, e.Data);
        };

        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to begin draining output for strategy {StrategyId} run {RunId}.", entry.StrategyId, entry.RunId);
        }

        Append(entry, $"{DateTime.UtcNow:HH:mm:ss} | runner started (pid {entry.ProcessId}, run {entry.RunId}, {entry.Underlying} x{entry.Lots}, {entry.Risk.Describe()})");

        tail?.Start(OutputPollInterval);
        entry.ExitMonitor = Task.Run(() => MonitorExitAsync(entry));
        return true;
    }

    /// <summary>One line of the runner's log file, into its console.</summary>
    private static void OnRunnerLine(RunningStrategy entry, RunnerOutputLog.Line line)
    {
        Append(entry, RunnerOutputLog.ToConsole(line, DateTime.UtcNow));
        if (line.IsStderr)
        {
            entry.LastStderrLine = line.Text;
        }
        if (RunnerOutputLog.ParseExit(line.Text) is { } exit)
        {
            Volatile.Write(ref entry.Shared.ExitLine, exit);
        }
    }

    public RunningStrategy? Get(long runId)
        => _running.TryGetValue(runId, out var entry) ? entry : null;

    /// <summary>
    /// Replaces the run's risk rules atomically (a <c>with</c> copy that shares
    /// the entry's live state) so the next guard sweep enforces the new rules.
    /// Changing any trailing value resets the trailing peaks, so every trail
    /// re-arms from the P&amp;L of the next sweep instead of carrying a peak that
    /// belonged to a different rule. Returns the new entry, or null when the run
    /// is not running.
    /// </summary>
    public RunningStrategy? UpdateRisk(long runId, RiskRulesDto rules)
    {
        while (true)
        {
            if (!_running.TryGetValue(runId, out var current))
            {
                return null;
            }

            bool trailChanged = !RiskRulesDto.SameTrailing(current.Risk, rules);

            var updated = current with { Risk = rules };
            if (_running.TryUpdate(runId, updated, current))
            {
                if (trailChanged)
                {
                    updated.Trail.Reset();
                    if (rules.HasAnyTrailingRule)
                    {
                        Append(updated, $"{DateTime.UtcNow:HH:mm:ss} | trailing stops re-arm from the current P&L (rules changed)");
                    }
                }
                return updated;
            }
        }
    }

    /// <summary>Every active run of the strategy, oldest first.</summary>
    public IReadOnlyList<RunningStrategy> GetByStrategy(int strategyId)
        => _running.Values
            .Where(x => x.StrategyId == strategyId)
            .OrderBy(x => x.StartedUtc)
            .ThenBy(x => x.RunId)
            .ToList();

    /// <summary>The active run of the strategy on the underlying, if any (case-insensitive).</summary>
    /// <summary>
    /// A run of this strategy on this underlying, for one owner or for anyone.
    /// </summary>
    /// <param name="ownerUserId">
    /// When given, only that trader's run counts. Two traders running the same
    /// strategy on the same underlying is the ordinary case once each has their
    /// own account: the same signal, two books. Passing null asks the older
    /// question — is anyone running it — which is still what stopping a
    /// strategy by name needs.
    /// </param>
    public RunningStrategy? Find(int strategyId, string underlying, long? ownerUserId = null)
        => _running.Values.FirstOrDefault(x =>
            x.StrategyId == strategyId
            && string.Equals(x.Underlying, underlying, StringComparison.OrdinalIgnoreCase)
            && (ownerUserId is null || x.UserId == ownerUserId));

    /// <summary>How many runs one trader has open.</summary>
    public int CountFor(long userId) => _running.Values.Count(x => x.UserId == userId);

    /// <summary>Every active run, oldest first.</summary>
    public IReadOnlyList<RunningStrategy> List()
        => _running.Values.OrderBy(x => x.StartedUtc).ThenBy(x => x.RunId).ToList();

    /// <summary>
    /// Removes the entry and keeps a snapshot of its output so the run's logs
    /// stay readable after it has finished.
    /// </summary>
    public bool Remove(long runId)
    {
        if (!_running.TryRemove(runId, out var entry))
        {
            return false;
        }

        // One last read, so the snapshot ends with the runner's own last lines.
        entry.Shared.OutputTail?.Stop();

        string[] snapshot;
        lock (entry.LogLock)
        {
            snapshot = entry.Logs.ToArray();
        }

        lock (_finishedLock)
        {
            // Re-adding moves the run to the newest position instead of leaving
            // a duplicate behind that would evict this snapshot early.
            _finishedOrder.Remove(runId);
            _finishedOrder.AddLast(runId);
            _finishedLogs[runId] = snapshot;
            while (_finishedOrder.Count > FinishedLogCapacity)
            {
                var oldest = _finishedOrder.First!.Value;
                _finishedOrder.RemoveFirst();
                _finishedLogs.Remove(oldest);
            }
        }

        return true;
    }

    /// <summary>Drops the retained output (and eviction slot) of a finished run.</summary>
    private void ForgetFinished(long runId)
    {
        lock (_finishedLock)
        {
            _finishedLogs.Remove(runId);
            _finishedOrder.Remove(runId);
        }
    }

    /// <summary>
    /// Snapshots the running entry as one of its recent exits. A second record
    /// for the same run replaces the first. The rules recorded are the run's
    /// CURRENT ones (the caller may hold a copy from before a risk update).
    /// </summary>
    /// <remarks>
    /// Kept per strategy, account and underlying, at most
    /// <see cref="ExitsPerAccountAndUnderlying"/> each, so one account's busy
    /// day can never push another account's exits out. Until 28 Sep they were
    /// kept per strategy, five of them, against six runs a day; on 25 Sep
    /// admin's exits 249, 252, 255 and 258 fell off, and "Realized today" was
    /// ₹1,176 short.
    /// </remarks>
    public void RecordExit(RunningStrategy entry, string reason)
    {
        var current = Get(entry.RunId) ?? entry;

        var exit = new LastExit(
            entry.StrategyId, entry.Name, entry.RunId, reason, DateTime.UtcNow,
            entry.Underlying, entry.SpotSymbol, entry.Lots, current.StopLoss, current.Target,
            entry.StartedBy, entry.StartedUtc, current.Risk, entry.UserId);

        var key = new ExitKey(entry.StrategyId, entry.UserId, entry.Underlying.ToUpperInvariant());
        var exits = _lastExits.GetOrAdd(key, _ => new List<LastExit>());
        lock (exits)
        {
            exits.RemoveAll(x => x.RunId == entry.RunId);
            exits.Insert(0, exit);
            if (exits.Count > ExitsPerAccountAndUnderlying)
            {
                exits.RemoveRange(ExitsPerAccountAndUnderlying, exits.Count - ExitsPerAccountAndUnderlying);
            }
        }
    }

    /// <summary>
    /// Recent exits of the strategy, newest first — every account's, or only
    /// <paramref name="ownerUserId"/>'s. A trader's view must pass their id:
    /// another account's exits carry its run ids, underlyings and stop reasons.
    /// </summary>
    public IReadOnlyList<LastExit> GetLastExits(int strategyId, long? ownerUserId = null)
    {
        var found = new List<LastExit>();
        foreach (var (key, exits) in _lastExits)
        {
            if (key.StrategyId != strategyId) continue;
            if (ownerUserId is long owner && key.UserId != owner) continue;

            lock (exits)
            {
                found.AddRange(exits);
            }
        }

        return found
            .OrderByDescending(x => x.AtUtc)
            .ThenByDescending(x => x.RunId)
            .ToList();
    }

    /// <summary>The newest exit of the strategy (of one account's runs, when given), if any.</summary>
    public LastExit? GetLastExit(int strategyId, long? ownerUserId = null)
        => GetLastExits(strategyId, ownerUserId).FirstOrDefault();

    /// <summary>The remembered exit of one run, if it is still kept.</summary>
    public LastExit? GetExitByRun(long runId)
    {
        foreach (var exits in _lastExits.Values)
        {
            lock (exits)
            {
                var match = exits.FirstOrDefault(x => x.RunId == runId);
                if (match is not null) return match;
            }
        }
        return null;
    }

    public void AppendLog(long runId, string line)
    {
        if (_running.TryGetValue(runId, out var entry))
        {
            Append(entry, $"{DateTime.UtcNow:HH:mm:ss} | {line}");
        }
    }

    /// <summary>
    /// The most recent <paramref name="take"/> lines, oldest first — from the
    /// live entry, or from the retained snapshot of a finished run.
    /// </summary>
    public IReadOnlyList<string> GetLogs(long runId, int take)
    {
        int count = Math.Clamp(take, 1, RunningStrategy.LogCapacity);

        if (_running.TryGetValue(runId, out var entry))
        {
            lock (entry.LogLock)
            {
                var lines = entry.Logs.ToArray();
                return lines.Skip(Math.Max(0, lines.Length - count)).ToList();
            }
        }

        lock (_finishedLock)
        {
            if (_finishedLogs.TryGetValue(runId, out var finished))
            {
                return finished.Skip(Math.Max(0, finished.Length - count)).ToList();
            }
        }

        return Array.Empty<string>();
    }

    public bool AddSignal(long runId, object signal)
    {
        if (!_running.TryGetValue(runId, out var entry)) return false;

        lock (entry.SignalLock)
        {
            entry.Signals.Insert(0, signal);
            if (entry.Signals.Count > RunningStrategy.SignalCapacity)
            {
                entry.Signals.RemoveRange(RunningStrategy.SignalCapacity, entry.Signals.Count - RunningStrategy.SignalCapacity);
            }
        }
        return true;
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<object> GetSignals(long runId)
    {
        if (!_running.TryGetValue(runId, out var entry)) return Array.Empty<object>();

        lock (entry.SignalLock)
        {
            return entry.Signals.ToList();
        }
    }

    private static void Append(RunningStrategy entry, string line)
    {
        lock (entry.LogLock)
        {
            entry.Logs.Enqueue(line);
            while (entry.Logs.Count > RunningStrategy.LogCapacity)
            {
                entry.Logs.Dequeue();
            }
            entry.Shared.LastLogUtc = DateTime.UtcNow;
        }
    }

    private async Task MonitorExitAsync(RunningStrategy entry)
    {
        var process = entry.Process;
        int exitCode = -1;
        bool exitCodeKnown = false;

        try
        {
            await process.WaitForExitAsync();
            exitCode = process.ExitCode;
            exitCodeKnown = true;
        }
        catch (Exception ex)
        {
            // An adopted (non-child) process reports no exit code on Unix; that
            // is expected, not a monitor failure.
            if (entry.Adopted)
            {
                _logger.LogDebug(ex, "Exit code of adopted strategy run {RunId} is not available.", entry.RunId);
            }
            else
            {
                _logger.LogWarning(ex, "Exit monitor for strategy {StrategyId} run {RunId} failed.", entry.StrategyId, entry.RunId);
            }
        }

        // The runner has written its last line (the EXIT line among them):
        // read it before deciding what to say about the exit.
        entry.Shared.OutputTail?.Stop();

        // An adopted runner is not our child, so the OS keeps its exit code
        // from us; its EXIT line says what it was, and why.
        var exitLine = Volatile.Read(ref entry.Shared.ExitLine);
        if (!exitCodeKnown && exitLine is not null)
        {
            exitCode = exitLine.Code;
        }
        bool codeKnown = exitCodeKnown || exitLine is not null;

        Append(entry, !codeKnown
            ? $"{DateTime.UtcNow:HH:mm:ss} | runner exited (exit code unknown)"
            : exitCodeKnown
                ? $"{DateTime.UtcNow:HH:mm:ss} | runner exited with code {exitCode}"
                : $"{DateTime.UtcNow:HH:mm:ss} | runner exited with code {exitCode} (from its EXIT line)");

        // A deliberate stop (StrategyRunControl) owns the bookkeeping and disposes
        // the process once it is done with it; the monitor only reports the exit.
        if (!entry.TryClaimStop())
        {
            return;
        }

        var reason = codeKnown
            ? $"Runner exited (code {exitCode})"
            : entry.Adopted
                ? "Runner exited (adopted after API restart; exit code unknown)"
                : "Runner exited (exit code unknown)";
        if (codeKnown && exitCode != 0 && ExitCause(entry, exitCodeKnown ? null : exitLine) is { } cause)
        {
            reason += $": {cause}";
        }

        _logger.LogWarning("Strategy {StrategyId} ({Name}) run {RunId} on {Underlying} exited on its own: {Reason}",
            entry.StrategyId, entry.Name, entry.RunId, entry.Underlying, reason);

        // The runner died with its positions still open: nothing else guards them
        // (the risk guard only watches registry entries), so square them off here
        // before the run is closed, exactly as a stop would.
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var control = scope.ServiceProvider.GetRequiredService<StrategyRunControl>();
            await control.HandleRunnerExitAsync(entry, reason, codeKnown && exitCode == 0 ? null : reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to finish exit of strategy {StrategyId} run {RunId}.", entry.StrategyId, entry.RunId);

            // Never leave the registry pointing at a dead process.
            RecordExit(entry, reason);
            Remove(entry.RunId);
            if (entry.StopCompletion.TrySetResult(new StrategyRunControl.StopResult(true, 0, StillOpen: null)))
                LeaveUnfinished(entry.RunId, reason, "runner", reason);
            try { process.Dispose(); } catch { /* already gone */ }
        }
    }

    /// <summary>
    /// Why a runner ended with a non-zero code, in a few words: its last
    /// stderr line, as always. From an EXIT line, "uncaught KeyError: 'ltp'"
    /// says it outright; "sys.exit(2)" says only that the runner chose to stop,
    /// and the stderr line before it says why.
    /// </summary>
    private static string? ExitCause(RunningStrategy entry, RunnerOutputLog.Exit? exitLine)
    {
        var stderr = string.IsNullOrWhiteSpace(entry.LastStderrLine) ? null : entry.LastStderrLine.Trim();
        if (exitLine is null) return stderr;

        return exitLine.Reason.StartsWith("sys.exit(", StringComparison.Ordinal)
            ? stderr ?? exitLine.Reason
            : exitLine.Reason;
    }
}
