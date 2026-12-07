namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One expiry of one underlying's option chain, read once a minute: the forward
/// its options are priced on, our own IV and greeks at every strike near the
/// money, and the chain-wide numbers the views and alerts read.
/// </summary>
/// <remarks>
/// <para>
/// Derived from <see cref="OptionChainSnapshot"/>, which stays the raw record:
/// the first capture of each minute is priced with Black-76 on the forward
/// implied by its own calls and puts, and written here once. Live, replay, the
/// views and the alerts then read the same stored row, so an alert means the
/// same thing replayed as it did live, and a chart of a day is one range read
/// rather than a pass over a day of captures.
/// </para>
/// <para>
/// The per-strike numbers are parallel arrays over <see cref="Strikes"/>, one
/// element per strike within a few percent of the forward, ascending. A null
/// element is a value that could not be had (no price, or a price no
/// volatility explains), never a zero.
/// </para>
/// <para>
/// A minute the recorder missed can be filled from Dhan's 1-minute option
/// history (<see cref="OptionHistoryBar"/>), which holds only the strikes around
/// the money and last-trade prices. Such a row says so in <see cref="Source"/>
/// and leaves the chain-wide totals empty: a put-call ratio over 21 strikes is
/// not the market's.
/// </para>
/// </remarks>
public class OptionChainMinute
{
    /// <summary>The source a row filled from the option history carries.</summary>
    public const string HistorySource = "history";

    public string Underlying { get; set; } = string.Empty;
    public DateOnly ExpiryDate { get; set; }

    /// <summary>The minute, UTC, the capture fell in. One row per underlying, expiry and minute.</summary>
    public DateTime MinuteUtc { get; set; }

    /// <summary>The capture this row was computed from; for a history row, the end of its bar.</summary>
    public DateTime CapturedUtc { get; set; }

    /// <summary>The recorder ("dhan", "fyers"), or <see cref="HistorySource"/>.</summary>
    public string Source { get; set; } = string.Empty;

    public decimal SpotPrice { get; set; }

    /// <summary>The forward from put-call parity; the spot when no pair could be read (see <see cref="ForwardBasis"/>).</summary>
    public decimal Forward { get; set; }

    /// <summary>"parity" (mids), "parity-ltp" (last trades) or "spot".</summary>
    public string ForwardBasis { get; set; } = string.Empty;

    /// <summary>How many strikes the parity forward was the median of.</summary>
    public short ForwardStrikes { get; set; }

    /// <summary>Calendar years to the contract's close on expiry day; zero or less once it has stopped.</summary>
    public double YearsToExpiry { get; set; }

    /// <summary>The strike nearest the forward.</summary>
    public decimal? AtmStrike { get; set; }

    /// <summary>Our ATM IV in percent: the mean of the call's and put's at <see cref="AtmStrike"/>, either alone when the other has none.</summary>
    public float? AtmIv { get; set; }
    public float? AtmCallIv { get; set; }
    public float? AtmPutIv { get; set; }

    /// <summary>The recorder's own IV at the same strike, in percent, as it was stored: for comparison only.</summary>
    public float? VendorAtmIv { get; set; }

    /// <summary>Call plus put at <see cref="AtmStrike"/>, each at its mid when quoted, else its last trade.</summary>
    public decimal? StraddlePrice { get; set; }

    /// <summary>"mid", "ltp" or "mixed".</summary>
    public string? StraddleBasis { get; set; }

    /// <summary>The strike nearest the spot: the chain page's ATM.</summary>
    public decimal? SpotAtmStrike { get; set; }

    /// <summary>
    /// The last-trade straddle at <see cref="SpotAtmStrike"/>: what the straddle
    /// band's research read at 09:30 (bar closes at the strike nearest NIFTY).
    /// </summary>
    public decimal? SpotStraddleLtp { get; set; }

    /// <summary>IV of the put nearest 25 delta minus IV of the call nearest 25 delta, in volatility points.</summary>
    public float? Skew25 { get; set; }

    public long? TotalCallOi { get; set; }
    public long? TotalPutOi { get; set; }

    /// <summary>Change against each contract's baseline: the previous close as the recorder had it.</summary>
    public long? TotalCallOiChange { get; set; }
    public long? TotalPutOiChange { get; set; }
    public long? TotalCallVolume { get; set; }
    public long? TotalPutVolume { get; set; }

    public float? Pcr { get; set; }
    public float? PcrVolume { get; set; }
    public decimal? MaxPain { get; set; }
    public decimal? CallWall { get; set; }
    public long? CallWallOi { get; set; }
    public decimal? PutWall { get; set; }
    public long? PutWallOi { get; set; }

    /// <summary>Strikes in the capture, either side present.</summary>
    public short StrikeCount { get; set; }

    /// <summary>Strikes in <see cref="Strikes"/> with an IV on at least one side.</summary>
    public short PricedStrikeCount { get; set; }

    // ---- per strike, aligned with Strikes -------------------------------

    public double[] Strikes { get; set; } = [];

    /// <summary>The price each IV was solved from: mid when quoted, else last trade.</summary>
    public float?[] CallPrice { get; set; } = [];
    public float?[] PutPrice { get; set; } = [];

    /// <summary>Each side's own Black-76 IV, percent.</summary>
    public float?[] CallIv { get; set; } = [];
    public float?[] PutIv { get; set; } = [];

    /// <summary>
    /// The strike's IV: the out-of-the-money side's (puts below the forward,
    /// calls at or above it), else the other side's. The greeks are priced on it.
    /// </summary>
    public float?[] Iv { get; set; } = [];

    public float?[] CallDelta { get; set; } = [];
    public float?[] PutDelta { get; set; } = [];

    /// <summary>Per point of the forward; the same for the call and the put on one IV.</summary>
    public float?[] Gamma { get; set; } = [];

    /// <summary>Per volatility point; the same for both sides.</summary>
    public float?[] Vega { get; set; } = [];

    /// <summary>Per calendar day; the same for both sides at r = 0.</summary>
    public float?[] Theta { get; set; } = [];

    /// <summary>The recorder's IVs as stored, percent.</summary>
    public float?[] CallVendorIv { get; set; } = [];
    public float?[] PutVendorIv { get; set; } = [];

    /// <summary>Open interest in units (lots times lot size), as the recorder stores it.</summary>
    public long?[] CallOi { get; set; } = [];
    public long?[] PutOi { get; set; } = [];

    /// <summary>Open interest against each contract's baseline.</summary>
    public long?[] CallOiChange { get; set; } = [];
    public long?[] PutOiChange { get; set; } = [];
}
