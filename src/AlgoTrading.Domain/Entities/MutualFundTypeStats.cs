namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One fund type's past figures as of one NAV day: the median direct-plan growth-option fund's returns, the spread of
/// the 5-year returns, the median volatility and the median worst fall. Computed with the nightly ranking from the same
/// checked NAVs. Table <c>mf_type_stats</c>, one row per type, replaced by the next run.
/// </summary>
/// <remarks>
/// A type is one SEBI category however AMFI spells it, or a part of one (FundTypes in the infrastructure: the index
/// funds by the index they track). The funds are the type's active direct-plan growth-option schemes with a NAV on
/// <see cref="AsOfDate"/>. Returns and falls are fractions (0.065 is 6.5%). Past figures: what happened, not a forecast.
/// </remarks>
public class MutualFundTypeStats
{
    /// <summary>"liquid", "short-duration", "index-nifty-50".</summary>
    public string TypeId { get; set; } = string.Empty;

    public DateOnly AsOfDate { get; set; }

    /// <summary>The type's direct-plan growth-option funds with a NAV on the day.</summary>
    public int Funds { get; set; }

    /// <summary>The median fund's trailing CAGR over each period, and how many funds had the period.</summary>
    public double? Median1y { get; set; }
    public int Funds1y { get; set; }
    public double? Median3y { get; set; }
    public int Funds3y { get; set; }
    public double? Median5y { get; set; }
    public int Funds5y { get; set; }
    public double? Median10y { get; set; }
    public int Funds10y { get; set; }

    /// <summary>The 25th and 75th percentiles of the funds' 5-year CAGRs: the middle half of the funds lies between.</summary>
    public double? Quartile1_5y { get; set; }
    public double? Quartile3_5y { get; set; }

    /// <summary>The median annualised volatility of daily NAV returns (each fund's over 3 years, or 1 when younger).</summary>
    public double? MedianVolatility { get; set; }

    /// <summary>
    /// The median of each fund's largest fall from a running peak since <see cref="WorstFallFrom"/>, counting only the
    /// funds with NAVs from before <see cref="WorstFallAliveBefore"/> (so every one went through March 2020); negative.
    /// </summary>
    public double? WorstFall { get; set; }
    public int WorstFallFunds { get; set; }
    public DateOnly WorstFallFrom { get; set; }
    public DateOnly WorstFallAliveBefore { get; set; }

    /// <summary>The 25th and 75th percentiles of the funds' 10-year CAGRs.</summary>
    public double? Quartile1_10y { get; set; }
    public double? Quartile3_10y { get; set; }

    /// <summary>
    /// The typical fund's own largest fall, so it can be told with its dates: of the funds behind
    /// <see cref="WorstFall"/>, the one whose fall is nearest the median (the lower scheme code on a tie). Its fall, the
    /// running high it fell from, the low, and the first day it was back at that high (null when it has not been).
    /// </summary>
    public int? TypicalFallScheme { get; set; }
    public double? TypicalFall { get; set; }
    public DateOnly? TypicalFallPeak { get; set; }
    public DateOnly? TypicalFallTrough { get; set; }
    public DateOnly? TypicalFallRecovered { get; set; }

    /// <summary>
    /// The median of each fund's worst 12 months in a row since <see cref="WorstFallFrom"/> (the lowest change from a NAV
    /// to the NAV a year later), among the <see cref="WorstYearFunds"/> funds with NAVs from before
    /// <see cref="WorstFallAliveBefore"/>; a fraction, negative when the worst 12 months lost money. With the 12 months
    /// of the fund nearest the median (the lower scheme code on a tie), so it can be told with its dates.
    /// </summary>
    public double? WorstYear { get; set; }
    public int WorstYearFunds { get; set; }
    public DateOnly? WorstYearStart { get; set; }
    public DateOnly? WorstYearEnd { get; set; }

    /// <summary>
    /// The month (its first day) in which the most of those funds' worst 12 months ended, and how many ended in it; the
    /// middle fund's month on a tie, else the earliest. The middle fund's 12 months need not be the type's common bad
    /// year: 15 of 16 balanced advantage funds had their worst ending in March 2020, the middle one in September 2025.
    /// </summary>
    public DateOnly? WorstYearCommonMonth { get; set; }
    public int WorstYearCommonFunds { get; set; }

    public DateTime ComputedUtc { get; set; }
}
