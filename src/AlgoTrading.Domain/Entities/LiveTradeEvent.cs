namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One line of the live trading log: everything that happened on the way from
/// a strategy's signal to a broker fill, and every owner action on a script.
/// Never deleted. Never carries a token, a secret or an account number.
/// </summary>
public class LiveTradeEvent
{
    public long Id { get; set; }

    public DateTime AtUtc { get; set; }

    /// <summary>The IST date the line belongs to: what the log page and the download select by.</summary>
    public DateOnly TradingDay { get; set; }

    /// <summary>"SHADOW", "LIVE", or empty for a line about no order (an owner action, a day summary).</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>One of <see cref="LiveTradeEventKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>"info", "warn" or "error": how the page colours the line.</summary>
    public string Severity { get; set; } = LiveTradeSeverity.Info;

    public long? UserId { get; set; }

    public long? RunId { get; set; }

    public string StrategyName { get; set; } = string.Empty;

    public string? Symbol { get; set; }

    public string? Side { get; set; }

    public int? Lots { get; set; }

    /// <summary>Units (lots × lot size).</summary>
    public int? Quantity { get; set; }

    /// <summary>The line's price: a limit, a fill, an exit.</summary>
    public decimal? Price { get; set; }

    public decimal? Bid { get; set; }

    public decimal? Ask { get; set; }

    public decimal? Ltp { get; set; }

    /// <summary>The underlying index at the time.</summary>
    public decimal? IndexPrice { get; set; }

    public int? Attempt { get; set; }

    public string? OrderId { get; set; }

    public string? Tag { get; set; }

    public long? PositionId { get; set; }

    /// <summary>Net P&amp;L after charges, on lines that close a trade or a day.</summary>
    public decimal? Pnl { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>The rest, as JSON, for the download: charges, slippage, counts, the broker's answer.</summary>
    public string? DataJson { get; set; }
}

public static class LiveTradeEventKinds
{
    public const string Signal = "Signal";
    public const string OrderSent = "OrderSent";
    public const string Attempt = "Attempt";
    public const string Fill = "Fill";
    public const string Miss = "Miss";
    public const string Cancel = "Cancel";
    public const string Reject = "Reject";
    public const string Error = "Error";
    public const string Exit = "Exit";
    public const string TradeClosed = "TradeClosed";
    public const string Problem = "Problem";
    public const string OwnerAction = "OwnerAction";
    public const string Reconcile = "Reconcile";
    public const string DayEnd = "DayEnd";

    /// <summary>The SL order at the broker was placed.</summary>
    public const string Sl = "SL";
}

public static class LiveTradeSeverity
{
    public const string Info = "info";
    public const string Warn = "warn";
    public const string Error = "error";
}
