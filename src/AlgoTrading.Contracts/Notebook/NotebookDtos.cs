using System.Text.Json;

namespace AlgoTrading.Contracts.Notebook;

/// <summary>One cell. <paramref name="Kind"/> is note (Markdown), data or python; the last two both run as Python.</summary>
public sealed record NotebookCell(string Id, string Kind, string Source);

/// <summary>A notebook as the list beside the page shows it.</summary>
public class NotebookSummary
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;

    /// <summary>The compare-and-set token a client hands back on save and on run.</summary>
    public int Version { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string? UpdatedBy { get; set; }

    /// <summary>When a run last ended, how long it took and whether every cell was right; null before the first.</summary>
    public DateTime? RanUtc { get; set; }
    public int? RanMs { get; set; }
    public bool? RanOk { get; set; }
}

public sealed class NotebookDetail : NotebookSummary
{
    public IReadOnlyList<NotebookCell> Cells { get; set; } = [];
    public NotebookOutputs Outputs { get; set; } = new();

    /// <summary>The run that is on now, for a page opened in the middle of one; null when none is.</summary>
    public string? RunId { get; set; }
}

/// <summary>What the cells last made. A cell whose code, or any code above it, is no longer what ran is out of date.</summary>
public sealed class NotebookOutputs
{
    /// <summary>The runs the outputs come from, by id: when, and the code of each code cell, from the top.</summary>
    public Dictionary<string, NotebookRanCode> Runs { get; set; } = [];

    public Dictionary<string, NotebookCellOutput> Cells { get; set; } = [];
}

public sealed record NotebookRanCode(DateTime AtUtc, IReadOnlyList<string> Sources);

/// <param name="Run">Which of <see cref="NotebookOutputs.Runs"/> made it.</param>
/// <param name="At">The cell's place among that run's code cells, from 0.</param>
/// <param name="Outs">What it made, as notebook_box/host.py sends it: text, data, error, table, bars or candles.</param>
public sealed record NotebookCellOutput(string Run, int At, bool Ok, int Ms, IReadOnlyList<JsonElement> Outs);

public sealed class SaveNotebookRequest
{
    /// <summary>Trimmed; empty becomes "Untitled notebook".</summary>
    public string? Title { get; set; }
    public List<NotebookCell>? Cells { get; set; }

    /// <summary>The version the client loaded; not read when creating.</summary>
    public int Version { get; set; }
}

public sealed class RunNotebookRequest
{
    /// <summary>The saved version to run.</summary>
    public int Version { get; set; }

    /// <summary>Run from the top to this cell; null runs them all.</summary>
    public string? Through { get; set; }
}

/// <summary>A run as it goes: the events after the ones the client has.</summary>
/// <param name="Next">What to ask with next time.</param>
/// <param name="Events">start, out and end of cells, in order.</param>
/// <param name="Error">Why the run itself could not go on; a cell's own error is one of its outputs.</param>
public sealed record NotebookRunProgress(string Id, bool Running, int Next, IReadOnlyList<JsonElement> Events, bool Ok, string? Error);
