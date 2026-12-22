namespace AlgoTrading.Domain.Entities;

/// <summary>
/// Whether one script's trades go to the broker: the owner's choice, made on
/// the console, for one strategy of one account. A script with no row, or with
/// <see cref="LiveRouteModes.Off"/>, trades on paper only, as it always has.
/// </summary>
/// <remarks>
/// Keyed by the account and the strategy, not by a run: the desk starts a new
/// run every morning, and the owner picks a script once, not every day.
/// </remarks>
public class LiveRoute
{
    public long Id { get; set; }

    /// <summary>The account whose runs of <see cref="StrategyName"/> are routed.</summary>
    public long UserId { get; set; }

    public string StrategyName { get; set; } = string.Empty;

    /// <summary>One of <see cref="LiveRouteModes"/>.</summary>
    public string Mode { get; set; } = LiveRouteModes.Off;

    /// <summary>Lots per entry, as the owner chose them. No cap in code.</summary>
    public int Lots { get; set; } = 1;

    /// <summary>
    /// Set when the router stopped this script's new orders because something
    /// was wrong (an order whose outcome is unknown, a broker/desk mismatch).
    /// Cleared only by the owner, on the console. Exits still go.
    /// </summary>
    public string? HaltReason { get; set; }

    public DateTime? HaltedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public string UpdatedBy { get; set; } = string.Empty;
}

/// <summary>The three states of a <see cref="LiveRoute"/>.</summary>
public static class LiveRouteModes
{
    /// <summary>Paper only. The default.</summary>
    public const string Off = "Off";

    /// <summary>Every order is worked out and logged, and none is sent.</summary>
    public const string Shadow = "Shadow";

    /// <summary>Orders go to Upstox.</summary>
    public const string Live = "Live";

    public static readonly IReadOnlyList<string> All = [Off, Shadow, Live];

    /// <summary>The mode as stored, or null when it is not one of the three.</summary>
    public static string? Parse(string? mode) =>
        All.FirstOrDefault(m => string.Equals(m, mode?.Trim(), StringComparison.OrdinalIgnoreCase));
}
