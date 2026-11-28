namespace AlgoTrading.Contracts.Widget;

/// <summary>
/// What the price widgets draw: three indices and GIFT Nifty, with the market's
/// state. Read-only and price-only, so a widget key on a phone carries no access
/// to orders, positions or accounts. The shape is documented in docs/widget-api.md.
/// </summary>
public sealed class WidgetQuotesResponse
{
    public DateTime ServerUtc { get; set; }

    /// <summary>"open", "preopen", "evening", "weekend" or "holiday".</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>What a widget shows while prices are still ("Fri close", "Close", a holiday's name); null while open.</summary>
    public string? Chip { get; set; }

    /// <summary>The holiday's short display name on an exchange holiday, otherwise null.</summary>
    public string? HolidayName { get; set; }

    public DateTime NextOpenUtc { get; set; }

    /// <summary>The IST date the prices and the day's change belong to (yyyy-MM-dd).</summary>
    public string SessionDate { get; set; } = string.Empty;

    /// <summary>Always NIFTY 50, BANK NIFTY, SENSEX, in that order.</summary>
    public List<WidgetIndexQuote> Indices { get; set; } = [];

    /// <summary>GIFT Nifty, when the platform has a quote for it.</summary>
    public WidgetGiftQuote? Gift { get; set; }
}

public sealed class WidgetIndexQuote
{
    /// <summary>"NIFTY", "BANKNIFTY" or "SENSEX".</summary>
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Exchange { get; set; } = string.Empty;

    public decimal? Price { get; set; }
    public decimal? Change { get; set; }
    public decimal? ChangePercent { get; set; }
    public decimal? PreviousClose { get; set; }

    /// <summary>Against the last close of the previous week.</summary>
    public decimal? WeekChange { get; set; }
    public decimal? WeekChangePercent { get; set; }

    public DateTime? UpdatedUtc { get; set; }

    /// <summary>True only while the market is open and the quote is under a minute old.</summary>
    public bool Live { get; set; }

    /// <summary>Closes every five minutes through the session, oldest first.</summary>
    public List<decimal> Intraday { get; set; } = [];

    /// <summary>Session closes from the previous week's last close to the session date.</summary>
    public List<WidgetDailyClose> Week { get; set; } = [];
}

public sealed class WidgetDailyClose
{
    /// <summary>IST date, yyyy-MM-dd.</summary>
    public string Date { get; set; } = string.Empty;
    public decimal Close { get; set; }
}

public sealed class WidgetGiftQuote
{
    public string Name { get; set; } = "GIFT Nifty";
    public decimal? Price { get; set; }
    public decimal? Change { get; set; }
    public decimal? ChangePercent { get; set; }
    public DateTime? UpdatedUtc { get; set; }

    /// <summary>True when the quote is under ten minutes old.</summary>
    public bool Live { get; set; }
}
