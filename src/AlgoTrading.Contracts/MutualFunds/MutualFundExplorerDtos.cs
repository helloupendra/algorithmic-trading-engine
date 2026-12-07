namespace AlgoTrading.Contracts.MutualFunds;

// GET api/MutualFunds/explore: the fund explorer. Every field named ...Pct is a percent (7.38 is 7.38%); dates are IST
// days. A null is a figure that is not known, never a zero. Facts only: a sort is the reader's choice of column, and a
// place among peers is a rank by a stated past return, never a rating or a recommendation.

/// <summary>One page of the explorer: the schemes that match, in the order asked for, and what the figures are.</summary>
public class MutualFundExploreResponse
{
    /// <summary>The NAV day every return and the volatility end on (the nightly ranking's); null before its first run.</summary>
    public DateOnly? AsOf { get; set; }

    /// <summary>When the nightly ranking that holds the figures ran.</summary>
    public DateTime? ComputedUtc { get; set; }

    /// <summary>The schemes that match the search and filters, before paging.</summary>
    public int Total { get; set; }

    /// <summary>
    /// How many of the schemes that match have too little history for figures: less than a year of NAVs, or a growth
    /// option the nightly ranking has no row for. Counted whether or not they are left out.
    /// </summary>
    public int ShortHistory { get; set; }

    /// <summary>True when those schemes were left out (fullHistory=true): <see cref="Total"/> then counts the rest.</summary>
    public bool ShortHistoryHidden { get; set; }

    public int Skip { get; set; }
    public int Take { get; set; }

    /// <summary>The column sorted by: name, return1y, return3y, return5y, return10y, ter or volatility.</summary>
    public string Sort { get; set; } = string.Empty;

    /// <summary>"asc" or "desc". Schemes without the figure come last either way.</summary>
    public string Dir { get; set; } = string.Empty;

    public List<MutualFundExploreRowDto> Rows { get; set; } = new();

    /// <summary>Every category among the active schemes, with how many there are, for the category filter.</summary>
    public List<MutualFundExploreCategoryDto> Categories { get; set; } = new();

    /// <summary>
    /// The fund types among the active schemes (one SEBI category however AMFI spells it; index funds by the index they
    /// track), in four families, for the type filter.
    /// </summary>
    public List<MutualFundExploreTypeDto> Types { get; set; } = new();

    /// <summary>What the figures are and what is not shown, in plain words.</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>One scheme in the explorer.</summary>
public class MutualFundExploreRowDto
{
    public int SchemeCode { get; set; }
    public string SchemeName { get; set; } = string.Empty;
    public string Amc { get; set; } = string.Empty;

    /// <summary>The category as shown: "Equity Scheme - Large Cap Fund (open-ended)".</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>The category filter's key.</summary>
    public string CategoryKey { get; set; } = string.Empty;

    /// <summary>The fund type ("liquid", "index-nifty-50"); null for a category no type covers yet.</summary>
    public string? TypeId { get; set; }

    /// <summary>Years money put in cannot be taken out: 3 for an ELSS (tax saver) scheme, its index funds included; null for none.</summary>
    public int? LockInYears { get; set; }

    /// <summary>"direct", "regular" or "unknown".</summary>
    public string Plan { get; set; } = string.Empty;

    /// <summary>"growth" or "idcw".</summary>
    public string Option { get; set; } = string.Empty;

    public decimal? LastNav { get; set; }
    public DateOnly? LastNavDate { get; set; }

    /// <summary>Past trailing returns to <see cref="MutualFundExploreResponse.AsOf"/> as CAGRs (1 year: the plain return).</summary>
    public double? Return1yPct { get; set; }
    public double? Return3yPct { get; set; }
    public double? Return5yPct { get; set; }
    public double? Return10yPct { get; set; }

    /// <summary>The scheme's place by each period's return among its peers (1 = highest), and how many peers had one.</summary>
    public int? Rank1y { get; set; }
    public int? Peers1y { get; set; }
    public int? Rank3y { get; set; }
    public int? Peers3y { get; set; }
    public int? Rank5y { get; set; }
    public int? Peers5y { get; set; }
    public int? Rank10y { get; set; }
    public int? Peers10y { get; set; }

    /// <summary>Annualised volatility of daily NAV returns over <see cref="VolatilityYears"/> years.</summary>
    public double? VolatilityPct { get; set; }
    public int? VolatilityYears { get; set; }

    /// <summary>The plan's total expense ratio, percent a year, in effect on <see cref="TerDate"/>.</summary>
    public double? TerPct { get; set; }
    public DateOnly? TerDate { get; set; }

    /// <summary>Why the scheme has no figures, when it has none (an IDCW option, not in the ranking).</summary>
    public string? Missing { get; set; }

    /// <summary>
    /// The newest NAV jump in the ranking's window that is not a market move: a face-value change scaled out, or a
    /// jump no return is computed across (then the periods spanning it are blank). Null when there is none.
    /// </summary>
    public string? NavNote { get; set; }
}

/// <summary>A category the filter offers.</summary>
public class MutualFundExploreCategoryDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;

    /// <summary>Active growth and IDCW schemes in it.</summary>
    public int Schemes { get; set; }
}

/// <summary>A fund type the filter offers.</summary>
public class MutualFundExploreTypeDto
{
    /// <summary>"liquid", "index-nifty-50".</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>SEBI's name: "Liquid Fund".</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>"debt", "hybrid", "equity" or "other".</summary>
    public string Family { get; set; } = string.Empty;

    public bool ForBeginners { get; set; }

    /// <summary>Active growth and IDCW schemes of the type.</summary>
    public int Schemes { get; set; }

    /// <summary>The category names AMFI files the type's schemes under: "Debt Scheme - Liquid Fund (open-ended)" and its 2026 spelling.</summary>
    public List<string> AmfiNames { get; set; } = new();
}
