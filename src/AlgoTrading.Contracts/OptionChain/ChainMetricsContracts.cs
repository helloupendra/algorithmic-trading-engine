namespace AlgoTrading.Contracts.OptionChain;

/// <summary>
/// One minute of one expiry, priced by the platform: Black-76 on the forward
/// read from the chain by put-call parity. IVs are in percent.
/// </summary>
public class ChainMinuteResponse
{
    public DateTime MinuteUtc { get; set; }
    public DateTime CapturedUtc { get; set; }

    /// <summary>The recorder ("dhan", "fyers"), or "history" for a minute filled from Dhan's 1-minute option history (strikes around the money only).</summary>
    public string Source { get; set; } = string.Empty;

    public decimal SpotPrice { get; set; }
    public decimal Forward { get; set; }

    /// <summary>"parity" (from mids), "parity-ltp" (from last trades) or "spot" (no pair could be read).</summary>
    public string ForwardBasis { get; set; } = string.Empty;
    public int ForwardStrikes { get; set; }

    /// <summary>Calendar days to the contract's close on expiry day (15:30 IST for an index option).</summary>
    public double DaysToExpiry { get; set; }

    /// <summary>The strike nearest the forward.</summary>
    public decimal? AtmStrike { get; set; }
    public float? AtmIv { get; set; }
    public float? AtmCallIv { get; set; }
    public float? AtmPutIv { get; set; }

    /// <summary>The recorder's own IV at the same strike (mean of call and put), as stored: shown beside ours, never instead of it.</summary>
    public float? VendorAtmIv { get; set; }

    public decimal? StraddlePrice { get; set; }
    public string? StraddleBasis { get; set; }
    public float? Skew25 { get; set; }
    public float? Pcr { get; set; }
    public decimal? MaxPain { get; set; }
    public decimal? CallWall { get; set; }
    public decimal? PutWall { get; set; }
    public int StrikeCount { get; set; }
    public int PricedStrikeCount { get; set; }
}

/// <summary>One strike of the smile at one minute. Greeks are per unit; multiply by the lot size for rupees.</summary>
public class ChainSmileStrikeResponse
{
    public double Strike { get; set; }

    /// <summary>The strike's IV: the out-of-the-money side's, else the other side's.</summary>
    public float? Iv { get; set; }
    public float? CallIv { get; set; }
    public float? PutIv { get; set; }
    public float? CallVendorIv { get; set; }
    public float? PutVendorIv { get; set; }
    public float? CallPrice { get; set; }
    public float? PutPrice { get; set; }
    public float? CallDelta { get; set; }
    public float? PutDelta { get; set; }
    public float? Gamma { get; set; }
    public float? Vega { get; set; }
    public float? Theta { get; set; }
    public long? CallOi { get; set; }
    public long? PutOi { get; set; }
}

/// <summary>One expiry's ATM reading at the same minute, for the term structure.</summary>
public class ChainTermPointResponse
{
    public DateOnly ExpiryDate { get; set; }
    public DateTime MinuteUtc { get; set; }
    public double DaysToExpiry { get; set; }
    public decimal Forward { get; set; }
    public string ForwardBasis { get; set; } = string.Empty;
    public decimal? AtmStrike { get; set; }
    public float? AtmIv { get; set; }
    public float? VendorAtmIv { get; set; }
    public decimal? StraddlePrice { get; set; }
    public float? Skew25 { get; set; }
    public string Source { get; set; } = string.Empty;
}

/// <summary>
/// The smile of one expiry at one minute, the term structure across the
/// expiries recorded that day, and the ATM IV through the session.
/// </summary>
public class ChainVolatilityResponse
{
    public string Underlying { get; set; } = string.Empty;
    public DateOnly? ExpiryDate { get; set; }

    /// <summary>The IST day the minute belongs to.</summary>
    public DateOnly? SessionDate { get; set; }
    public DateTime ServerUtc { get; set; }
    public int? LotSize { get; set; }

    /// <summary>The newest priced minute at or before the clock; null when none is priced yet.</summary>
    public ChainMinuteResponse? Minute { get; set; }

    /// <summary>Strikes near the forward, ascending.</summary>
    public List<ChainSmileStrikeResponse> Smile { get; set; } = new();

    /// <summary>Every expiry with a priced minute that day, nearest first, each at its newest minute at or before the clock.</summary>
    public List<ChainTermPointResponse> Term { get; set; } = new();

    /// <summary>The expiry's minutes that day, oldest first, up to the clock.</summary>
    public List<ChainMinuteResponse> Day { get; set; } = new();
}

/// <summary>One minute's column of the open-interest heat-map, aligned with <see cref="ChainHeatmapResponse.Strikes"/>.</summary>
public class ChainHeatmapColumnResponse
{
    public DateTime MinuteUtc { get; set; }
    public string Source { get; set; } = string.Empty;
    public decimal SpotPrice { get; set; }
    public decimal Forward { get; set; }

    /// <summary>Open interest in units; null where the minute has no reading at the strike.</summary>
    public List<long?> CallOi { get; set; } = new();
    public List<long?> PutOi { get; set; } = new();

    /// <summary>Against each contract's baseline: the previous close as recorded, or the session's first bar for a history minute.</summary>
    public List<long?> CallOiChange { get; set; } = new();
    public List<long?> PutOiChange { get; set; } = new();
}

/// <summary>Open interest by strike and minute through one session of one expiry.</summary>
public class ChainHeatmapResponse
{
    public string Underlying { get; set; } = string.Empty;
    public DateOnly? ExpiryDate { get; set; }
    public DateOnly? SessionDate { get; set; }
    public DateTime ServerUtc { get; set; }
    public int? LotSize { get; set; }

    /// <summary>The strikes shown, ascending: the day's range of the spot and a margin of strikes either side.</summary>
    public List<double> Strikes { get; set; } = new();

    public List<ChainHeatmapColumnResponse> Columns { get; set; } = new();
}

/// <summary>
/// The straddle band for one session: spot at 09:30 IST plus or minus 1.62 times
/// E, where E is the 09:30 ATM straddle scaled to the rest of the day.
/// </summary>
public class StraddleBandResponse
{
    public string Underlying { get; set; } = string.Empty;
    public DateOnly Date { get; set; }
    public DateOnly? ExpiryDate { get; set; }

    /// <summary>"set", "pending" (before 09:30) or "unavailable" (see <see cref="Reason"/>).</summary>
    public string State { get; set; } = "unavailable";
    public string? Reason { get; set; }

    /// <summary>The capture the straddle was read from.</summary>
    public DateTime? SetAtUtc { get; set; }
    public string? Source { get; set; }

    /// <summary>The index at 09:30: the 09:29 one-minute close, else the capture's spot.</summary>
    public decimal? SpotAtSet { get; set; }

    /// <summary>"bar" (the index's 09:29 one-minute close) or "capture".</summary>
    public string? SpotBasis { get; set; }
    public decimal? AtmStrike { get; set; }

    /// <summary>ATM call plus put at their last trades.</summary>
    public decimal? Straddle { get; set; }

    /// <summary>Trading sessions after the day up to and including the expiry; 0 on expiry day.</summary>
    public int? SessionsToExpiry { get; set; }

    /// <summary>E, in index points.</summary>
    public decimal? ExpectedMove { get; set; }
    public decimal Multiple { get; set; }
    public decimal? Upper { get; set; }
    public decimal? Lower { get; set; }
    public bool ExpiryDay { get; set; }

    /// <summary>On expiry day only: the wider multiple expiry days needed in the study, and its band.</summary>
    public decimal? WideMultiple { get; set; }
    public decimal? WideUpper { get; set; }
    public decimal? WideLower { get; set; }

    /// <summary>The index's highest high and lowest low from 09:30 to 15:30, from its one-minute bars; null without bars.</summary>
    public decimal? HighSinceSet { get; set; }
    public decimal? LowSinceSet { get; set; }
    public DateTime? BarsThroughUtc { get; set; }

    /// <summary>
    /// The band a break is measured against: <see cref="Multiple"/> on most
    /// days, <see cref="WideMultiple"/> on expiry day, where the study found
    /// the narrower band broken too often to mean anything.
    /// </summary>
    public decimal? BreakMultiple { get; set; }
    public decimal? BreakUpper { get; set; }
    public decimal? BreakLower { get; set; }

    /// <summary>The start of the first one-minute bar whose high reached <see cref="BreakUpper"/>; null while it has not.</summary>
    public DateTime? BrokeAboveUtc { get; set; }

    /// <summary>The start of the first one-minute bar whose low reached <see cref="BreakLower"/>; null while it has not.</summary>
    public DateTime? BrokeBelowUtc { get; set; }
}

/// <summary>A stretch of a session, both minutes included.</summary>
public class ChainGapWindowResponse
{
    /// <summary>"missing" (no capture), "thin" (far fewer strikes than usual), "stalled" (the recorder has gone quiet in an open session) or "history" (shown from the option history instead).</summary>
    public string Kind { get; set; } = string.Empty;
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public int Minutes { get; set; }

    /// <summary>For a thin stretch, the fewest strikes a capture in it carried.</summary>
    public int? Strikes { get; set; }
}

/// <summary>
/// What a day's recorded chain covers: the nearest expiry's captures against
/// the session's minutes, with every stretch that is missing, thin or stalled.
/// </summary>
public class ChainGapsResponse
{
    public string Underlying { get; set; } = string.Empty;
    public DateOnly Date { get; set; }

    /// <summary>The expiry the recorder follows every minute that day; null when nothing was recorded.</summary>
    public DateOnly? ExpiryDate { get; set; }
    public DateTime ServerUtc { get; set; }
    public bool IsTradingDay { get; set; }
    public bool MarketOpen { get; set; }
    public DateTime? SessionOpenUtc { get; set; }
    public DateTime? SessionCloseUtc { get; set; }
    public int Captures { get; set; }
    public int ExpectedMinutes { get; set; }
    public int RecordedMinutes { get; set; }
    public int MissingMinutes { get; set; }
    public int? TypicalStrikes { get; set; }
    public DateTime? LastCaptureUtc { get; set; }

    /// <summary>Set while the session is open and the recorder has written nothing for over three minutes: its last capture (null when there is none).</summary>
    public DateTime? StalledSinceUtc { get; set; }
    public bool Stalled { get; set; }
    public List<ChainGapWindowResponse> Windows { get; set; } = new();

    /// <summary>Minutes the views show from Dhan's 1-minute option history instead of a capture.</summary>
    public int HistoryMinutes { get; set; }
    public List<ChainGapWindowResponse> HistoryWindows { get; set; } = new();
}

/// <summary>How far the chain-minutes table has been filled.</summary>
public class ChainMetricsStatusResponse
{
    public bool Enabled { get; set; }
    public DateTime? LastPassUtc { get; set; }
    public DateTime? NewestCaptureUtc { get; set; }
    public long LiveRowsWritten { get; set; }
    public long BackfillRowsWritten { get; set; }
    public long HistoryRowsWritten { get; set; }
    public int BackfillDaysQueued { get; set; }
    public int BackfillDaysDone { get; set; }
    public string? BackfillCurrent { get; set; }
    public DateTime? BackfillFinishedUtc { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastErrorUtc { get; set; }
}
