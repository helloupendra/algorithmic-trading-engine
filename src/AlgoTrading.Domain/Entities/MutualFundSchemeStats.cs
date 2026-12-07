namespace AlgoTrading.Domain.Entities;

/// <summary>
/// One scheme's trailing returns as of one NAV day and its place among its peers by each, computed each night after
/// the NAV sync. Table <c>mf_scheme_stats</c>, one row per scheme, replaced by the next run.
/// </summary>
/// <remarks>
/// Peers are the active schemes of the same SEBI category (AMFI's spellings folded together), the same scheme type
/// (open-ended, close-ended, interval) and the same plan, growth option only, each with a NAV on <see cref="AsOfDate"/>.
/// A rank is 1 for the highest return; schemes with equal returns share a rank. A return the history does not cover
/// is null and the scheme is left out of that period's count. Facts only: a rank by a stated return, never a rating.
/// </remarks>
public class MutualFundSchemeStats
{
    public int SchemeCode { get; set; }

    /// <summary>The NAV day every return in the run ends on.</summary>
    public DateOnly AsOfDate { get; set; }

    /// <summary>The peer group: scheme type and SEBI category, lower case ("open ended|equity scheme - large cap fund").</summary>
    public string PeerKey { get; set; } = string.Empty;

    /// <summary>"direct" or "regular".</summary>
    public string Plan { get; set; } = string.Empty;

    /// <summary>Trailing CAGRs as fractions (0.0738 is 7.38%); null when the stored history does not cover the period.</summary>
    public double? Return1y { get; set; }

    public double? Return3y { get; set; }
    public double? Return5y { get; set; }

    /// <summary>1 for the highest return among the peers with one; null without a return.</summary>
    public int? Rank1y { get; set; }

    public int? Rank3y { get; set; }
    public int? Rank5y { get; set; }

    /// <summary>Peers (this scheme included) with a return for the period.</summary>
    public int? Peers1y { get; set; }

    public int? Peers3y { get; set; }
    public int? Peers5y { get; set; }

    /// <summary>The 10-year trailing CAGR, its rank and its peers, by the same rules as the shorter periods.</summary>
    public double? Return10y { get; set; }

    public int? Rank10y { get; set; }
    public int? Peers10y { get; set; }

    /// <summary>
    /// Annualised volatility of daily NAV returns, as a fraction, over the last 3 years, or the last year when the
    /// history is shorter (the report's <c>FundAnalytics.Volatility</c>); null without a year of history.
    /// </summary>
    public double? Volatility { get; set; }

    /// <summary>The years <see cref="Volatility"/> covers: 3 or 1.</summary>
    public int? VolatilityYears { get; set; }

    /// <summary>
    /// The plan's total expense ratio, in percent a year (1.95 is 1.95%), from AMFI's TER disclosure, matched by
    /// name as the report matches it; null when no TER scheme or more than one has the name.
    /// </summary>
    public double? TerPct { get; set; }

    /// <summary>The day <see cref="TerPct"/> is in effect for.</summary>
    public DateOnly? TerDate { get; set; }

    /// <summary>
    /// The newest NAV jump in the window the figures read that is not a market move (NavJumps in Infrastructure): a
    /// unit's face-value change scaled out, or a jump no return is computed across. Null when there is none.
    /// </summary>
    public string? NavNote { get; set; }

    public DateTime ComputedUtc { get; set; }
}
