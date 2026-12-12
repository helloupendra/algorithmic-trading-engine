namespace AlgoTrading.Domain.Entities;

/// <summary>
/// What the candles table holds for one (symbol, resolution): its first and last
/// candle and how many there are, as counted at <see cref="CountedUtc"/>.
/// </summary>
/// <remarks>
/// <c>GET api/MarketData/coverage</c> used to work this out per request with a
/// GROUP BY over every candle, which passed the 30-second command timeout once the
/// table held about 95 million rows. The background counter
/// (<c>CandleCoverageService</c>) keeps these rows instead: it recounts a pair
/// whose candles changed within a minute or two, and every pair once a night.
/// </remarks>
public class CandleCoverage
{
    /// <summary>The candles' symbol, e.g. "NSE:NIFTY50-INDEX".</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>The candles' resolution, as stored: "1", "5", "15", "D".</summary>
    public string Resolution { get; set; } = string.Empty;

    /// <summary>The earliest candle's start.</summary>
    public DateTime FirstUtc { get; set; }

    /// <summary>The latest candle's start.</summary>
    public DateTime LastUtc { get; set; }

    /// <summary>How many candles the pair has.</summary>
    public long BarCount { get; set; }

    /// <summary>When the pair was last counted.</summary>
    public DateTime CountedUtc { get; set; }
}
