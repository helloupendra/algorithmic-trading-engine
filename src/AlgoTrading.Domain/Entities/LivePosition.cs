namespace AlgoTrading.Domain.Entities;

/// <summary>
/// The live ledger: one position a routed script holds (or, in shadow, would
/// hold) at the broker, beside the paper fill it mirrors.
/// </summary>
public class LivePosition
{
    public long Id { get; set; }

    /// <summary>"SHADOW" or "LIVE".</summary>
    public string Mode { get; set; } = string.Empty;

    public DateOnly TradingDay { get; set; }

    public long UserId { get; set; }

    public long RunId { get; set; }

    public string StrategyName { get; set; } = string.Empty;

    public string Symbol { get; set; } = string.Empty;

    public int LotSize { get; set; }

    /// <summary>Units held now (lots × lot size). Zero once closed.</summary>
    public int Quantity { get; set; }

    /// <summary>Units bought in all.</summary>
    public int BoughtQuantity { get; set; }

    /// <summary>Units sold in all.</summary>
    public int SoldQuantity { get; set; }

    /// <summary>Average price of the units bought.</summary>
    public decimal EntryPrice { get; set; }

    /// <summary>Average price of the units sold.</summary>
    public decimal? ExitPrice { get; set; }

    /// <summary>The paper run's fill for the same entry: slippage is measured against it.</summary>
    public decimal? PaperEntryPrice { get; set; }

    public decimal? PaperExitPrice { get; set; }

    /// <summary>Orders sent for this position (each attempt is one), for the brokerage in the charges.</summary>
    public int Orders { get; set; }

    /// <summary>"Open" or "Closed".</summary>
    public string Status { get; set; } = "Open";

    /// <summary>Why it was closed. On an open position: the exit that was asked for and is not finished.</summary>
    public string? ExitReason { get; set; }

    /// <summary>The desk's tag on the SL order at the broker; null when there is none. Written before the order is sent.</summary>
    public string? SlTag { get; set; }

    /// <summary>The broker's id(s) of that order; null when its answer was lost (it is then found by its tag).</summary>
    public string? SlOrderId { get; set; }

    public decimal? SlTrigger { get; set; }

    public decimal? SlLimit { get; set; }

    /// <summary>Units that order sells.</summary>
    public int? SlQuantity { get; set; }

    public DateTime? SlSentUtc { get; set; }

    public decimal? GrossPnl { get; set; }

    public decimal? Charges { get; set; }

    public decimal? NetPnl { get; set; }

    public DateTime OpenedUtc { get; set; }

    public DateTime? ClosedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }
}
