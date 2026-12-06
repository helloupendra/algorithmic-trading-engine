namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One Strategy Lab backtest: a checked spec over an IST date range, run by <c>tools/lab_runner.py</c>
/// (docs/modules/strategy_lab.md, section 4).
/// </summary>
/// <remarks>
/// The spec is copied in when the run is made, after the checker filled its defaults, so the run reads the same
/// tomorrow whatever happens to the saved strategy. The runner reports through the API only: progress, then one
/// verdict (the result, or the reason it failed).
/// </remarks>
public class LabRun
{
    public long Id { get; set; }

    /// <summary>The saved strategy it was started from; null for an unsaved spec or once that strategy is deleted.</summary>
    public long? StrategyId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The checked spec (defaults filled) the runner reads.</summary>
    public string SpecJson { get; set; } = "{}";

    /// <summary>First IST trading day of the period.</summary>
    public DateOnly FromDate { get; set; }

    /// <summary>Last IST trading day of the period, inclusive.</summary>
    public DateOnly ToDate { get; set; }

    /// <summary>One of <see cref="LabRunStatus.All"/>.</summary>
    public string Status { get; set; } = LabRunStatus.Pending;

    /// <summary>0–100, as the runner last reported it.</summary>
    public int Progress { get; set; }

    /// <summary>The runner's latest progress line, or how the run ended.</summary>
    public string? Message { get; set; }

    /// <summary>The report (section 5 of the design) once the run completed; null before.</summary>
    public string? ResultJson { get; set; }

    /// <summary>Why the run failed; null otherwise.</summary>
    public string? Error { get; set; }

    /// <summary>The runner's pid while it runs; kept afterwards for the record.</summary>
    public int? ProcessId { get; set; }

    /// <summary>The account that started it.</summary>
    public long UserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When its runner was launched; null while it waits its turn.</summary>
    public DateTime? StartedUtc { get; set; }

    /// <summary>When it completed, failed or was stopped.</summary>
    public DateTime? CompletedUtc { get; set; }
}

/// <summary>Where a <see cref="LabRun"/> is in its life.</summary>
public static class LabRunStatus
{
    /// <summary>Waiting its turn: one Lab run runs at a time.</summary>
    public const string Pending = "Pending";

    /// <summary>Its runner has been launched.</summary>
    public const string Running = "Running";

    /// <summary>The runner sent its result.</summary>
    public const string Completed = "Completed";

    /// <summary>The runner said why it could not finish, or died without a verdict.</summary>
    public const string Failed = "Failed";

    /// <summary>Stopped from the console before it finished.</summary>
    public const string Stopped = "Stopped";

    public static readonly IReadOnlyList<string> All = [Pending, Running, Completed, Failed, Stopped];

    /// <summary>True while the run may still change: waiting, or running.</summary>
    public static bool IsOpen(string? status) => status is Pending or Running;
}
