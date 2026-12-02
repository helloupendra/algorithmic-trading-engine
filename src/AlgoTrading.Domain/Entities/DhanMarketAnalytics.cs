namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One headline from Dhan's news API (<c>POST /data/newsheadline</c>, ₹999 plan), as
/// the recorder first saw it: Dhan's own sentiment, category and stock codes.
/// </summary>
/// <remarks>
/// Kept apart from <see cref="NewsItem"/>, the RSS headlines: those are scored by
/// the desk's own model and read by the forecasts, and a second source in the same
/// table would change what the forecasts see. Insert-only, like the RSS recorder: a
/// headline seen again matches <see cref="DedupKey"/> and is skipped, so
/// <see cref="FirstSeenUtc"/> is always the first sighting.
/// </remarks>
public class DhanNewsItem
{
    public long Id { get; set; }

    /// <summary>When the recorder first saw the item. Never updated.</summary>
    public DateTime FirstSeenUtc { get; set; }

    /// <summary>Dhan's publish time, read as IST; null when absent or unreadable.</summary>
    public DateTime? PublishedUtc { get; set; }

    /// <summary>The publish time as Dhan sent it ("2026-11-13 10:42:00").</summary>
    public string PublishedText { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    /// <summary>Dhan's overall sentiment, lower-case: positive, negative or neutral; empty when none.</summary>
    public string Sentiment { get; set; } = string.Empty;

    /// <summary>Dhan's category ("COMPANIES", "EQUITY_MARKETS", …).</summary>
    public string Category { get; set; } = string.Empty;

    public string SubCategory { get; set; } = string.Empty;

    /// <summary>The company the item is about; empty for market-wide news.</summary>
    public string StockName { get; set; } = string.Empty;

    public string Isin { get; set; } = string.Empty;

    /// <summary>The NSE security id ("nseScripCode"), the one the live feed and the instrument import use.</summary>
    public int? NseSecurityId { get; set; }

    public int? BseScripCode { get; set; }

    /// <summary>The NSE trading symbol ("smSymbol"): RELIANCE, IDEA.</summary>
    public string Symbol { get; set; } = string.Empty;

    public string DisplaySymbol { get; set; } = string.Empty;

    /// <summary>SHA-256 (hex) of the title, the publish time and the stock: the duplicate check.</summary>
    public string DedupKey { get; set; } = string.Empty;
}

/// <summary>
/// One ranked row of Dhan's market movers (<c>POST /data/marketmovers</c>, ₹999 plan)
/// in one snapshot: which query it answered, its rank, and every field Dhan sends.
/// </summary>
/// <remarks>
/// Snapshots are taken on the quarter hours of the session. One snapshot is several
/// queries (<see cref="Query"/>, e.g. "FUTSTK OI_GAINERS"), each up to 100 rows.
/// </remarks>
public class DhanMarketMover
{
    public long Id { get; set; }

    /// <summary>The quarter-hour slot the snapshot belongs to.</summary>
    public DateTime SnapshotUtc { get; set; }

    /// <summary>When Dhan answered.</summary>
    public DateTime FetchedUtc { get; set; }

    /// <summary>The query's name: its instrument group and category ("FUTSTK OI_GAINERS", "EQUITY PRICE_LOSERS").</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>The ranking category asked for: HIGHEST_OI, OI_GAINERS, OI_LOSERS, TOP_VOLUME, PRICE_GAINERS, PRICE_LOSERS.</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>The expiry the query named, for futures and options.</summary>
    public DateOnly? RequestExpiry { get; set; }

    /// <summary>1 is the top of the ranking.</summary>
    public int Rank { get; set; }

    public string SecurityId { get; set; } = string.Empty;
    public string ExchangeSegment { get; set; } = string.Empty;
    public string TradingSymbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>OPTIDX, OPTSTK, FUTSTK, EQUITY…</summary>
    public string Instrument { get; set; } = string.Empty;

    public DateOnly? Expiry { get; set; }
    public decimal? StrikePrice { get; set; }
    public decimal? TickSize { get; set; }
    public int? LotSize { get; set; }
    public decimal? Ltp { get; set; }
    public decimal? Change { get; set; }
    public decimal? ChangePercent { get; set; }
    public long? Volume { get; set; }
    public decimal? TradedValue { get; set; }
    public string UnderlyingSecurityId { get; set; } = string.Empty;
    public decimal? UnderlyingLtp { get; set; }
    public decimal? PremiumDiscount { get; set; }
    public decimal? PremiumDiscountPercent { get; set; }
    public long? OpenInterest { get; set; }
    public long? OpenInterestChange { get; set; }
    public decimal? OpenInterestChangePercent { get; set; }

    /// <summary>The put-call ratio of the option universe the row belongs to; options only.</summary>
    public decimal? PutCallRatio { get; set; }
}

/// <summary>
/// One indicator of one day's cross-check of the desk's own indicator values against
/// Dhan's Technical Data (<c>POST /data/technical</c>, ₹999 plan): a symbol, a candle
/// length, an indicator, both values and the tolerance they were held to.
/// </summary>
/// <remarks>
/// Kept for every day, never overwritten by the scheduled run, so a drift shows over
/// time. The fields from <see cref="Status"/> to <see cref="Note"/> describe the symbol
/// and candle length as a whole and repeat on each of its indicators. A manual re-run
/// of a day replaces that day's rows.
/// </remarks>
public class DhanTechnicalCheck
{
    public long Id { get; set; }

    /// <summary>The IST trading day checked: the session whose close both sides were read after.</summary>
    public DateOnly CheckDay { get; set; }

    /// <summary>When the check ran.</summary>
    public DateTime CheckedUtc { get; set; }

    /// <summary>The platform's symbol, "NSE:NIFTY50-INDEX" or "NSE:RELIANCE-EQ".</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>Dhan's timeframe: "D" (daily) or "5" (5-minute).</summary>
    public string Timeframe { get; set; } = string.Empty;

    /// <summary>Dhan's identifier: SMA_20, EMA_20, EMA_50, RSI_14 or MACD_HIST.</summary>
    public string Indicator { get; set; } = string.Empty;

    /// <summary>The desk's value on the candle Dhan's values were matched to; null when it could not be computed.</summary>
    public double? Ours { get; set; }

    /// <summary>Dhan's value; null when Dhan did not send it.</summary>
    public double? Dhan { get; set; }

    /// <summary>Ours minus Dhan's.</summary>
    public double? Difference { get; set; }

    /// <summary>The largest difference that still counts as agreeing, in the indicator's own unit.</summary>
    public double? Tolerance { get; set; }

    /// <summary>Whether this indicator agreed; null when it was not compared.</summary>
    public bool? Within { get; set; }

    /// <summary>
    /// For the symbol and candle length: "ok"; "mismatch" (the candles agree, an indicator
    /// does not); "candles" (the 20-candle SMA disagrees, so the candles themselves differ);
    /// "skipped" (not compared, <see cref="Note"/> says why).
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>
    /// How many candles before the desk's latest Dhan's values matched best: 0 when both
    /// were on the same last candle, 1 when Dhan's were a candle behind.
    /// </summary>
    public int? Lag { get; set; }

    /// <summary>The start of the candle the values were compared on.</summary>
    public DateTime? CandleUtc { get; set; }

    /// <summary>Candles the desk's values were computed from (the warm-up included).</summary>
    public int CandlesRead { get; set; }

    /// <summary>Where the desk's candles came from: the candle store's sources ("dhan", "live", "fyers") and "live-bars" for a day built from the live 1-minute bars.</summary>
    public string CandleSource { get; set; } = string.Empty;

    /// <summary>Why it was skipped, or what is worth knowing about the comparison.</summary>
    public string Note { get; set; } = string.Empty;
}

/// <summary>
/// One F&amp;O stock's fundamentals from Dhan's Company Info (<c>POST /data/companyinfo</c>)
/// in one week's snapshot: the key figures as columns and Dhan's whole answer as JSON.
/// </summary>
/// <remarks>
/// A snapshot is taken every week (Saturday, see <c>DhanCompanyInfoSchedule</c>) and never
/// overwritten, so a change over time (FII holding falling for three quarters, the PE
/// re-rating) is a query over <see cref="WeekOf"/>. Dhan sends the figures as numbers or
/// as strings, and sends null for one it does not have; a null here is "Dhan did not say".
/// </remarks>
public class DhanCompanyInfoSnapshot
{
    public long Id { get; set; }

    /// <summary>The Monday of the IST week the snapshot belongs to.</summary>
    public DateOnly WeekOf { get; set; }

    /// <summary>When Dhan answered.</summary>
    public DateTime TakenUtc { get; set; }

    /// <summary>The NSE trading symbol: RELIANCE, M&amp;M.</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>Dhan's NSE_EQ security id.</summary>
    public long SecurityId { get; set; }

    /// <summary>Market capitalisation, ₹ crore.</summary>
    public decimal? MarketCapCr { get; set; }

    public string Sector { get; set; } = string.Empty;
    public string Industry { get; set; } = string.Empty;

    /// <summary>Dividend yield, percent.</summary>
    public decimal? DividendYield { get; set; }

    /// <summary>Trailing twelve months' earnings per share, ₹.</summary>
    public decimal? Eps { get; set; }

    /// <summary>Trailing twelve months' EBITDA, ₹ crore.</summary>
    public decimal? EbitdaCr { get; set; }

    /// <summary>Book value per share, ₹.</summary>
    public decimal? BookValue { get; set; }

    public decimal? High52Week { get; set; }
    public decimal? Low52Week { get; set; }

    public decimal? PeRatio { get; set; }
    public decimal? PbRatio { get; set; }
    public decimal? DebtToEquity { get; set; }

    /// <summary>The PE over its sector's PE.</summary>
    public decimal? PeToSectorPe { get; set; }

    /// <summary>Return on equity, percent.</summary>
    public decimal? Roe { get; set; }

    /// <summary>Return on capital employed, percent.</summary>
    public decimal? Roce { get; set; }

    /// <summary>The quarter the holdings are for, as Dhan sends it ("202609"); empty when Dhan sends none.</summary>
    public string ReportingPeriod { get; set; } = string.Empty;

    /// <summary>Promoter and promoter group holding, percent of shares.</summary>
    public decimal? PromoterHolding { get; set; }

    /// <summary>Foreign institutional holding, percent of shares.</summary>
    public decimal? FiiHolding { get; set; }

    /// <summary>The change in FII holding from the previous quarter, percentage points.</summary>
    public decimal? FiiHoldingChange { get; set; }

    /// <summary>Domestic institutional holding, percent of shares.</summary>
    public decimal? DiiHolding { get; set; }

    /// <summary>The change in DII holding from the previous quarter, percentage points.</summary>
    public decimal? DiiHoldingChange { get; set; }

    /// <summary>Public (retail) holding, percent of shares.</summary>
    public decimal? PublicHolding { get; set; }

    /// <summary>Dhan's answer as it came (<c>data</c> with its CO, RATIOS and SHP sections), the industry averages included.</summary>
    public string RawJson { get; set; } = "{}";
}
