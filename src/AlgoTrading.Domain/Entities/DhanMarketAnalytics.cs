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
