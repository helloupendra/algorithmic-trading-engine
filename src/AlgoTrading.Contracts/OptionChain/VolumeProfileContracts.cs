namespace AlgoTrading.Contracts.OptionChain;

/// <summary>
/// The volume profile page's data: the last few sessions of one future, the
/// nearest that had not expired by the last session, as one-minute bars from the
/// 09:15 open to its close (15:30, and 15:45 since 7 Dec 2026). The page builds
/// the profile (volume at price) from them.
/// </summary>
public sealed class VolumeProfileResponse
{
    public string Underlying { get; set; } = string.Empty;

    /// <summary>The last session asked for (IST); the sessions run up to it.</summary>
    public DateOnly ThroughDate { get; set; }

    public DateTime ServerUtc { get; set; }

    /// <summary>True while the last session is today and the future is trading.</summary>
    public bool Live { get; set; }

    /// <summary>Why something is missing, in words; null when nothing is.</summary>
    public string? Reason { get; set; }

    public List<VolumeProfileSessionResponse> Sessions { get; set; } = [];
}

/// <summary>
/// One session of the future. The arrays are parallel, one entry per recorded
/// minute; <see cref="Minutes"/> counts from 09:15 IST, up to <see cref="SessionMinutes"/>.
/// </summary>
public sealed class VolumeProfileSessionResponse
{
    public DateOnly Date { get; set; }

    /// <summary>The contract read: the same one for every session of a response, so their levels compare.</summary>
    public string FutureSymbol { get; set; } = string.Empty;

    /// <summary>
    /// The future nearest its expiry on that day, the one the footprint page
    /// followed. Around a monthly expiry it differs from <see cref="FutureSymbol"/>,
    /// and so do the two pages' prices for that day.
    /// </summary>
    public string? NearestSymbol { get; set; }

    /// <summary>
    /// The day's highest and lowest traded price: of the bars, and of every trade
    /// recorded that day, which now and then holds one the bars missed.
    /// </summary>
    public decimal DayHigh { get; set; }
    public decimal DayLow { get; set; }

    /// <summary>How many minutes the contract traded that day.</summary>
    public int SessionMinutes { get; set; }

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
