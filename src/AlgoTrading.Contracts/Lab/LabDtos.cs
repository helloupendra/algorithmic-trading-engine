// src/AlgoTrading.Contracts/Lab/LabDtos.cs
using System.Text.Json;

namespace AlgoTrading.Contracts.Lab;

// The Strategy Lab's API (docs/modules/strategy_lab.md, section 4). A spec and a
// result are carried as raw JSON: their shapes belong to backtest/lab/spec.py and
// backtest/lab/report.py, and re-modelling them here would be a second copy to
// keep in step.

/// <summary>A saved strategy as the Lab's list shows it.</summary>
public class LabStrategyListItem
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime UpdatedUtc { get; set; }

    /// <summary>The newest run started from this strategy; null when it never ran.</summary>
    public LabLastRun? LastRun { get; set; }
}

/// <summary>The newest run of a saved strategy.</summary>
public class LabLastRun
{
    public long Id { get; set; }
    public string Status { get; set; } = string.Empty;

    /// <summary>summary.net of a completed run, in rupees; null otherwise.</summary>
    public decimal? Net { get; set; }

    /// <summary>summary.trades of a completed run; null otherwise.</summary>
    public int? Trades { get; set; }

    public DateTime CreatedUtc { get; set; }
}

/// <summary>A saved strategy with its words and its spec, as the editor opens it.</summary>
public class LabStrategyResponse
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    /// <summary>The spec as it was saved; null while only the words are saved.</summary>
    public JsonElement? Spec { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>Body of POST and PUT /api/Lab/strategies.</summary>
public class SaveLabStrategyRequest
{
    /// <summary>Required; at most 120 characters.</summary>
    public string? Name { get; set; }

    /// <summary>The strategy in the owner's words.</summary>
    public string? Text { get; set; }

    /// <summary>One JSON object, or null. A strategy needs its words, its spec, or both.</summary>
    public JsonElement? Spec { get; set; }
}

/// <summary>Body of POST /api/Lab/parse.</summary>
public class LabParseRequest
{
    public string? Text { get; set; }
}

/// <summary>Body of POST /api/Lab/check.</summary>
public class LabCheckRequest
{
    public JsonElement? Spec { get; set; }
}

/// <summary>What one index has stored for the Lab: index minute bars, option minute bars, and the sessions both cover.</summary>
public class LabCoverageResponse
{
    public string Underlying { get; set; } = string.Empty;

    /// <summary>IST day of the first stored 1-minute index bar; null when there is none.</summary>
    public DateOnly? IndexFrom { get; set; }

    public DateOnly? IndexTo { get; set; }

    /// <summary>IST day of the first stored 1-minute option bar (option_history_bars); null when there is none.</summary>
    public DateOnly? OptionsFrom { get; set; }

    public DateOnly? OptionsTo { get; set; }

    /// <summary>Days with 1-minute index bars inside the span both the index and the options cover.</summary>
    public int Sessions { get; set; }

    /// <summary>When this answer was read from the database (it is kept for ten minutes).</summary>
    public DateTime ReadUtc { get; set; }
}

/// <summary>Body of POST /api/Lab/runs.</summary>
public class StartLabRunRequest
{
    /// <summary>The saved strategy the spec came from, if any.</summary>
    public long? StrategyId { get; set; }

    /// <summary>Defaults to the spec's own name.</summary>
    public string? Name { get; set; }

    /// <summary>Checked by lab_tool.py before anything is stored.</summary>
    public JsonElement? Spec { get; set; }

    /// <summary>First IST day, "yyyy-MM-dd".</summary>
    public string? From { get; set; }

    /// <summary>Last IST day, "yyyy-MM-dd", on or after <see cref="From"/>.</summary>
    public string? To { get; set; }
}

/// <summary>A run as the Lab's list shows it: never the report itself.</summary>
public class LabRunListItem
{
    public long Id { get; set; }
    public long? StrategyId { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>The spec's underlying ("NIFTY", "BANKNIFTY", "SENSEX").</summary>
    public string? Underlying { get; set; }

    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public string Status { get; set; } = string.Empty;
    public int Progress { get; set; }

    /// <summary>summary.net of a completed run, in rupees; null otherwise.</summary>
    public decimal? Net { get; set; }

    /// <summary>summary.trades of a completed run; null otherwise.</summary>
    public int? Trades { get; set; }

    public DateTime CreatedUtc { get; set; }
}

/// <summary>One run with its spec and, once completed, its report. The runner reads its instructions from this.</summary>
public class LabRunResponse
{
    public long Id { get; set; }
    public long? StrategyId { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>The checked spec, defaults filled.</summary>
    public JsonElement Spec { get; set; }

    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public string Status { get; set; } = string.Empty;
    public int Progress { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }

    /// <summary>The report (section 5 of the design); null until the run completes.</summary>
    public JsonElement? Result { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
}

/// <summary>Body of POST /api/Lab/runs/{id}/progress (runner only).</summary>
public class LabProgressRequest
{
    /// <summary>0–100; clamped. A fraction is rounded.</summary>
    public decimal? Progress { get; set; }

    public string? Message { get; set; }
}

/// <summary>Body of POST /api/Lab/runs/{id}/complete (runner only).</summary>
public class LabCompleteRequest
{
    /// <summary>The report: one JSON object.</summary>
    public JsonElement? Result { get; set; }
}

/// <summary>Body of POST /api/Lab/runs/{id}/fail (runner only).</summary>
public class LabFailRequest
{
    public string? Error { get; set; }
}
