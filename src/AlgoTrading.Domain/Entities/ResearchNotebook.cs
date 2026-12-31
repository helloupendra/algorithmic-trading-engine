namespace AlgoTrading.Domain.Entities;

/// <summary>
/// A research notebook: notes, lines that read past candles, Python and the results, top to bottom
/// (docs/modules/research_notebook.md).
/// </summary>
/// <remarks>
/// <see cref="Version"/> counts saves of the title and the cells and is the optimistic lock, as on a
/// <see cref="Whiteboard"/>. A run writes <see cref="OutputsJson"/> and the three fields under it and leaves the
/// version alone: what a notebook says did not change because it was run.
/// </remarks>
public class ResearchNotebook
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public long OwnerUserId { get; set; }

    /// <summary>The cells in order: <c>[{id, kind, source}]</c>, kind note, data or python.</summary>
    public string CellsJson { get; set; } = "[]";

    /// <summary>What each cell last made and the code it was made by; "{}" until the first run.</summary>
    public string OutputsJson { get; set; } = "{}";

    public int Version { get; set; } = 1;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public string? UpdatedBy { get; set; }

    public DateTime? RanUtc { get; set; }

    public int? RanMs { get; set; }

    public bool? RanOk { get; set; }
}
