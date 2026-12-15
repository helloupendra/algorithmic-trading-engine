namespace AlgoTrading.Contracts.OptionChain;

/// <summary>
/// The volume profile page's data: the last few sessions of the underlying's
/// busiest near-month future, one-minute bars of the cash session (09:15–15:29
/// IST). The page builds the profile (volume at price) from them.
/// </summary>
public sealed class VolumeProfileResponse
{
    public string Underlying { get; set; } = string.Empty;

    /// <summary>The last session asked for (IST); the sessions run up to it.</summary>
    public DateOnly ThroughDate { get; set; }

    public DateTime ServerUtc { get; set; }

    /// <summary>True while the last session is today and the cash session is on.</summary>
    public bool Live { get; set; }

    /// <summary>Why something is missing, in words; null when nothing is.</summary>
    public string? Reason { get; set; }

    public List<VolumeProfileSessionResponse> Sessions { get; set; } = [];
}

/// <summary>
/// One session of the future. The arrays are parallel, one entry per recorded
/// minute; <see cref="Minutes"/> counts from 09:15 IST (0 to 374).
/// </summary>
public sealed class VolumeProfileSessionResponse
{
    public DateOnly Date { get; set; }

    /// <summary>The contract read that day: of the near ones, the one that traded most.</summary>
    public string FutureSymbol { get; set; } = string.Empty;

    /// <summary>False only for today's session while it is still on.</summary>
    public bool Complete { get; set; }

    /// <summary>The future's premium over the index that day (median of close minus index close), in points; null without index bars.</summary>
    public decimal? Basis { get; set; }

    public DateTime? LastBarUtc { get; set; }

    public List<int> Minutes { get; set; } = [];
    public List<decimal> Open { get; set; } = [];
    public List<decimal> High { get; set; } = [];
    public List<decimal> Low { get; set; } = [];
    public List<decimal> Close { get; set; } = [];
    public List<long> Volume { get; set; } = [];
}
