namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One minute of one US listing from Dhan's Global Stocks Live Feed, built by the
/// night recorder (<c>market_data/live/dhan_global.py</c>) from the feed's trade
/// packets.
/// </summary>
/// <remarks>
/// <para>
/// Dhan sends a US stock's trade packet at most about once a second: its last
/// price, the day's volume so far and the trade's time. A minute bar keeps what
/// the morning briefing and the research ahead need (the session's path, its
/// open and its close) at a sixtieth of the rows a one-second quote would take
/// (docs/modules/dhan_connector.md, "US stocks at night").
/// </para>
/// <para>
/// Only trades of the regular session, 09:30 to the close New York time, make
/// bars; the closing print stamped at the close itself goes into the last minute.
/// A bar's minute is the trade's own time, read from the feed and checked against
/// the update time each packet also carries; <see cref="LastReceivedUtc"/> is when
/// the bar's last packet reached the recorder, by the server's clock.
/// </para>
/// </remarks>
public class DhanGlobalBar
{
    /// <summary>The minute's start (UTC), by trade time. With <see cref="SecurityId"/> the key; the hypertable's time column.</summary>
    public DateTime BarStartUtc { get; set; }

    /// <summary>Dhan's security id in its US list (<c>INX_EQ</c>).</summary>
    public long SecurityId { get; set; }

    /// <summary>The US session's date in New York.</summary>
    public DateOnly SessionDate { get; set; }

    /// <summary>The US ticker ("SPY").</summary>
    public string Ticker { get; set; } = string.Empty;

    /// <summary>Prices in US dollars, as Dhan sends them (float32, kept to four decimals).</summary>
    public decimal Open { get; set; }

    public decimal High { get; set; }

    public decimal Low { get; set; }

    public decimal Close { get; set; }

    /// <summary>Dhan's volume for the day so far at the bar's last trade; a minute's volume is the difference from the bar before.</summary>
    public long DayVolume { get; set; }

    /// <summary>Trade packets that made the bar (Dhan sends at most about one a second, so this is not a count of trades).</summary>
    public int Updates { get; set; }

    /// <summary>The bar's last trade's time (UTC), as read from the feed.</summary>
    public DateTime LastTradeUtc { get; set; }

    /// <summary>When the packet carrying that trade reached the recorder (UTC, the server's clock).</summary>
    public DateTime LastReceivedUtc { get; set; }
}

/// <summary>
/// One US listing's session as the night recorder saw it: the previous close
/// Dhan sent on subscribing, the session's open, high, low and close from its
/// trades, Dhan's own OHLC packet, and the reference values Dhan sends once.
/// One row per listing per New York date, written again as the night goes on.
/// </summary>
/// <remarks>
/// What the overnight line in the morning reads: <see cref="Close"/> against
/// <see cref="PrevClose"/>, and for an Indian ADR its price in rupees a share
/// (<see cref="NseSharesPerUnit"/>) against the NSE close. The pairing is stored
/// with the row, so a later change of an ADR's ratio does not rewrite history.
/// </remarks>
public class DhanGlobalSession
{
    /// <summary>The US session's date in New York. With <see cref="SecurityId"/> the key.</summary>
    public DateOnly SessionDate { get; set; }

    public long SecurityId { get; set; }

    public string Ticker { get; set; } = string.Empty;

    /// <summary><c>adr</c>, <c>india-fund</c> or <c>us</c> (DhanGlobalRoles).</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>The NSE share or index it is set against; null for US context.</summary>
    public string? NseSymbol { get; set; }

    /// <summary>For an ADR: NSE shares one depositary share stands for.</summary>
    public decimal? NseSharesPerUnit { get; set; }

    /// <summary>The previous session's close, from Dhan's previous-close packet.</summary>
    public decimal? PrevClose { get; set; }

    /// <summary>The first regular-session trade's price.</summary>
    public decimal? Open { get; set; }

    public decimal? High { get; set; }

    public decimal? Low { get; set; }

    /// <summary>
    /// The last regular-session trade's price. Dhan sent nothing after 16:00:00 New York on 4 Dec 2026, so this is
    /// its last trade before the close, which can be a few cents off the official closing-auction price; the next
    /// session's <see cref="PrevClose"/> is the official one.
    /// </summary>
    public decimal? Close { get; set; }

    public DateTime? FirstTradeUtc { get; set; }

    public DateTime? LastTradeUtc { get; set; }

    /// <summary>Dhan's volume for the day at the last regular-session trade.</summary>
    public long? DayVolume { get; set; }

    /// <summary>Dhan's own OHLC packet, the latest one (its close field holds the previous close until the session ends).</summary>
    public decimal? DhanOpen { get; set; }

    public decimal? DhanHigh { get; set; }

    public decimal? DhanLow { get; set; }

    public decimal? DhanClose { get; set; }

    /// <summary>When that OHLC packet arrived (UTC).</summary>
    public DateTime? DhanOhlcReceivedUtc { get; set; }

    /// <summary>Dhan's price band for the day, sent once on subscribing.</summary>
    public decimal? UpperCircuit { get; set; }

    public decimal? LowerCircuit { get; set; }

    /// <summary>The 52-week range, sent once on subscribing.</summary>
    public decimal? High52Week { get; set; }

    public decimal? Low52Week { get; set; }

    /// <summary>How the feed's trade times were read: <c>ist</c> (IST wall-clock as an epoch), <c>utc</c>, <c>since-1980</c>, or <c>arrival</c>.</summary>
    public string? TradeTimeReading { get; set; }

    /// <summary>When the row was last written (UTC).</summary>
    public DateTime UpdatedUtc { get; set; }
}
