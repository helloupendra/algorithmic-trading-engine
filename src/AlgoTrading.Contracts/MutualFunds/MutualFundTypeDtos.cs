namespace AlgoTrading.Contracts.MutualFunds;

// GET api/MutualFunds/types and GET api/MutualFunds/types/{id}/funds: the fund types the console's "Start here" and
// "Fund types" read for people new to funds. Every field named ...Pct is a percent (6.5 is 6.5%); dates are IST days. A
// null is a figure that is not known, never a zero. Past figures, from the nightly ranking: what happened, not a forecast.

/// <summary>Every fund type with its past figures.</summary>
public class MutualFundTypesResponse
{
    /// <summary>The NAV day the figures end on; null before the nightly ranking's first run.</summary>
    public DateOnly? AsOf { get; set; }

    public DateTime? ComputedUtc { get; set; }

    public List<MutualFundTypeDto> Types { get; set; } = new();

    /// <summary>What the figures are, in plain words.</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>A fund type: one SEBI category however AMFI spells it, or the index funds by the index they track.</summary>
public class MutualFundTypeDto
{
    /// <summary>"liquid", "short-duration", "index-nifty-50".</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>SEBI's name: "Short Duration Fund".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>"debt", "hybrid", "equity" or "other".</summary>
    public string Family { get; set; } = string.Empty;

    /// <summary>False for life-cycle, close-ended and interval schemes, which cannot be bought and sold on any day.</summary>
    public bool ForBeginners { get; set; }

    /// <summary>Null when the type had no direct-plan growth fund with a NAV on the day.</summary>
    public MutualFundTypeStatsDto? Stats { get; set; }
}

/// <summary>The median direct-plan growth fund of the type.</summary>
public class MutualFundTypeStatsDto
{
    /// <summary>Direct-plan growth funds of the type with a NAV on the day.</summary>
    public int Funds { get; set; }

    /// <summary>The median fund's average yearly growth (CAGR) over each period, and how many funds had it.</summary>
    public double? Median1yPct { get; set; }
    public int Funds1y { get; set; }
    public double? Median3yPct { get; set; }
    public int Funds3y { get; set; }
    public double? Median5yPct { get; set; }
    public int Funds5y { get; set; }
    public double? Median10yPct { get; set; }
    public int Funds10y { get; set; }

    /// <summary>The middle half of the funds' 5-year CAGRs lies between these (25th and 75th percentiles).</summary>
    public double? Quartile1_5yPct { get; set; }
    public double? Quartile3_5yPct { get; set; }

    public double? MedianVolatilityPct { get; set; }

    /// <summary>
    /// The median of each fund's largest fall from a peak since <see cref="WorstFallFrom"/>, among the
    /// <see cref="WorstFallFunds"/> funds with NAVs from before <see cref="WorstFallAliveBefore"/>; negative.
    /// </summary>
    public double? WorstFallPct { get; set; }
    public int WorstFallFunds { get; set; }
    public DateOnly WorstFallFrom { get; set; }
    public DateOnly WorstFallAliveBefore { get; set; }

    /// <summary>The middle half of the funds' 10-year CAGRs.</summary>
    public double? Quartile1_10yPct { get; set; }
    public double? Quartile3_10yPct { get; set; }

    /// <summary>The typical fund's own largest fall, with its dates; null when no fund of the type has one.</summary>
    public MutualFundTypicalFallDto? TypicalFall { get; set; }

    /// <summary>
    /// The median of each fund's worst 12 months in a row since <see cref="WorstFallFrom"/> (from a day's NAV to the NAV
    /// a year later), among the <see cref="WorstYearFunds"/> funds with NAVs from before
    /// <see cref="WorstFallAliveBefore"/>; negative when those 12 months lost money. With the start and end of the 12
    /// months of the fund nearest the median.
    /// </summary>
    public double? WorstYearPct { get; set; }
    public int WorstYearFunds { get; set; }
    public DateOnly? WorstYearStart { get; set; }
    public DateOnly? WorstYearEnd { get; set; }

    /// <summary>
    /// The month (its first day) in which the most of those funds' worst 12 months ended, and how many: told beside the
    /// middle fund's dates when the two differ, so its dates are not read as the type's bad year.
    /// </summary>
    public DateOnly? WorstYearCommonMonth { get; set; }
    public int WorstYearCommonFunds { get; set; }
}

/// <summary>
/// Of the funds behind the type's worst fall, the one whose fall is nearest the median: so the fall can be told with
/// dates ("from Jan 2020 to Mar 2020, back by Nov 2020").
/// </summary>
public class MutualFundTypicalFallDto
{
    public int SchemeCode { get; set; }
    public string SchemeName { get; set; } = string.Empty;

    /// <summary>Negative: -37.9 is a fall of 37.9% from the high.</summary>
    public double FallPct { get; set; }

    /// <summary>The high it fell from (the first day at that value), the low, and the first day back at the high.</summary>
    public DateOnly Peak { get; set; }
    public DateOnly Trough { get; set; }

    /// <summary>Null when it has not been back at the high by the as-of day.</summary>
    public DateOnly? Recovered { get; set; }
}

/// <summary>A type's funds by one fixed rule, written in <see cref="Rule"/>; not a choice of funds.</summary>
public class MutualFundTypeFundsResponse
{
    public string TypeId { get; set; } = string.Empty;
    public DateOnly? AsOf { get; set; }

    /// <summary>"Direct plan, Growth, at least 5 years old, no lock-in, lowest yearly cost first".</summary>
    public string Rule { get; set; } = string.Empty;

    /// <summary>The type's direct-plan growth funds with a NAV on the day.</summary>
    public int Funds { get; set; }

    /// <summary>Of those, the ones the rule keeps (before the list is cut to its length).</summary>
    public int Matching { get; set; }

    public List<MutualFundTypeFundDto> Rows { get; set; } = new();
}

public class MutualFundTypeFundDto
{
    public int SchemeCode { get; set; }
    public string SchemeName { get; set; } = string.Empty;
    public string Amc { get; set; } = string.Empty;

    /// <summary>The direct plan's total expense ratio, percent a year (its yearly cost), on <see cref="TerDate"/>.</summary>
    public double? TerPct { get; set; }
    public DateOnly? TerDate { get; set; }

    /// <summary>Average yearly growth over the past 5 years (CAGR), percent.</summary>
    public double? Return5yPct { get; set; }

    /// <summary>The plan's first NAV, and its age in whole years on the figures' day.</summary>
    public DateOnly FirstNavDate { get; set; }
    public int AgeYears { get; set; }
}
