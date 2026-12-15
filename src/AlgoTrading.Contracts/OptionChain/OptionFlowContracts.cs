namespace AlgoTrading.Contracts.OptionChain;

/// <summary>
/// One session of an index, candle by candle, with what the option chain and the
/// near-month future were doing under each candle: the futures volume and how
/// unusual it was, open interest and traded volume weighted by delta, the change
/// in the chain's open interest, the walls, and a four-point score of the side
/// each of those favours.
/// </summary>
/// <remarks>
/// The score is a sample reading, not a tested rule: the page says so.
/// OI and volume are in units (contracts times lot), as the chain reports them.
/// </remarks>
public class OptionFlowResponse
{
    public string Underlying { get; set; } = string.Empty;
    public DateOnly SessionDate { get; set; }

    /// <summary>The expiry whose chain was read: the nearest one recorded on the day.</summary>
    public DateOnly? ExpiryDate { get; set; }

    /// <summary>Candle length in minutes: 1, 5 or 15.</summary>
    public int Timeframe { get; set; }

    public DateTime ServerUtc { get; set; }

    /// <summary>True while the session is open and the last candle is still forming.</summary>
    public bool Live { get; set; }

    public string? IndexSymbol { get; set; }

    /// <summary>The future whose volume is read: the busiest of the near contracts on the day.</summary>
    public string? FutureSymbol { get; set; }

    /// <summary>The newest chain capture read, and the newest index bar.</summary>
    public DateTime? LastCaptureUtc { get; set; }
    public DateTime? LastBarUtc { get; set; }

    /// <summary>The day's first index price, and the high and low of its first 30 minutes (09:15–09:44 IST).</summary>
    public decimal? DayOpen { get; set; }
    public decimal? OpeningRangeHigh { get; set; }
    public decimal? OpeningRangeLow { get; set; }

    /// <summary>Strikes either side of the money that the delta-weighted sums read.</summary>
    public int StrikeWindow { get; set; }

    /// <summary>Why a part is missing, in words; null when nothing is.</summary>
    public string? Reason { get; set; }

    public List<OptionFlowCandleResponse> Candles { get; set; } = new();
}

/// <summary>One candle of the index with the chain and the future beneath it.</summary>
public class OptionFlowCandleResponse
{
    public DateTime StartUtc { get; set; }

    /// <summary>False for the candle still forming: its volume and score can change.</summary>
    public bool Complete { get; set; }

    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }

    /// <summary>The future's traded volume in the candle; null when fewer than 80% of its minutes were recorded.</summary>
    public long? FutureVolume { get; set; }

    /// <summary>How unusual that volume is: standard deviations from the mean of the 20 candles before it (reaching into the previous session).</summary>
    public double? VolumeZ { get; set; }

    /// <summary>
    /// Since the session's first capture: the open interest added on puts times
    /// their delta, less that added on calls times theirs, over the strikes near
    /// the money, at the candle's last capture. Above zero, puts were written
    /// (support below); below, calls were (resistance above).
    /// </summary>
    public double? OiDelta { get; set; }

    /// <summary>In the candle: call volume times delta less put volume times its size of delta. Above zero, the trading leaned to calls.</summary>
    public double? VolumeDelta { get; set; }

    /// <summary>The change in the chain's open interest near the money over the candle; null for the first candle.</summary>
    public double? OiChange { get; set; }

    /// <summary>The strike with the most call open interest at or above spot, and the most put at or below, at the candle's last capture.</summary>
    public decimal? CallWall { get; set; }
    public long? CallWallOi { get; set; }
    public decimal? PutWall { get; set; }
    public long? PutWallOi { get; set; }

    /// <summary>Put open interest over call, on the strikes read.</summary>
    public double? Pcr { get; set; }

    public decimal? Spot { get; set; }

    /// <summary>The capture the chain values are read from; the chain view can be asked for this moment.</summary>
    public DateTime? ChainAtUtc { get; set; }

    /// <summary>
    /// The points each side scored: "volume" (futures volume z ≥ 0.5, to the side the
    /// candle moved), "fresh" (the chain's OI rose and volume was not below normal,
    /// to the side the candle moved), "oiDelta" and "volDelta" (by their sign).
    /// </summary>
    public List<string> Call { get; set; } = new();
    public List<string> Put { get; set; } = new();
}
