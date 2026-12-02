namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One bar of one listed option contract, with its open interest: "RELIANCE
/// 29 Dec 2026 1,350 CE, 1 minute from 10:15 IST".
/// </summary>
/// <remarks>
/// The sibling of <see cref="OptionHistoryBar"/>, which names a series by its
/// distance from the money and lets the contract behind it change bar by bar.
/// Here the contract is fixed and named by the platform's own symbol, so a
/// row joins to <see cref="Instrument"/> and to the chain snapshots of the
/// same contract. Written after the close from Dhan's intraday history for the
/// F&amp;O stock-option contracts the chain recorder saw that day.
/// <para>
/// A TimescaleDB hypertable in one-day chunks, compressed once a few days old;
/// the Drive archive copies it a day at a time.
/// </para>
/// </remarks>
public class OptionContractBar
{
    /// <summary>The platform's contract symbol, "NSE:RELIANCE26DEC1350CE".</summary>
    public string Symbol { get; set; } = string.Empty;

    /// <summary>"RELIANCE", "M&amp;M": as in the instruments table and the chain snapshots.</summary>
    public string Underlying { get; set; } = string.Empty;

    public DateOnly ExpiryDate { get; set; }

    public decimal Strike { get; set; }

    /// <summary>"CE" or "PE".</summary>
    public string OptionType { get; set; } = string.Empty;

    /// <summary>"1m".</summary>
    public string Resolution { get; set; } = string.Empty;

    /// <summary>When the bar opened, UTC.</summary>
    public DateTime BarStartUtc { get; set; }

    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }

    /// <summary>Contracts traded in the bar, in units (not lots), as Dhan reports it.</summary>
    public long Volume { get; set; }

    /// <summary>Open interest at the bar, in units; null when the vendor reported none (zero is read as none).</summary>
    public long? OpenInterest { get; set; }

    /// <summary>Which connector produced this, e.g. "dhan".</summary>
    public string SourceKey { get; set; } = string.Empty;
}
