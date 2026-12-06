namespace AlgoTrading.Domain.Entities;

/// <summary>
/// A Strategy Lab strategy the owner saved: his own words and the spec the desk read from them
/// (docs/modules/strategy_lab.md, section 2).
/// </summary>
/// <remarks>
/// The spec is kept exactly as the editor sent it. It is checked again (<c>lab_tool.py check</c>) whenever a run
/// starts, so a spec saved before the checker learned a new rule cannot run unchecked.
/// </remarks>
public class LabStrategy
{
    public long Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The strategy in the owner's words; empty when he wrote the spec directly.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The spec as one JSON object; null while only the words are saved.</summary>
    public string? SpecJson { get; set; }

    /// <summary>The account that saved it.</summary>
    public long UserId { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }
}
