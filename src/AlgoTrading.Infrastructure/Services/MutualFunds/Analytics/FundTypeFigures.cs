using AlgoTrading.Domain.Entities;

namespace AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;

/// <summary>
/// A fund type's past figures from its funds' figures (<see cref="MutualFundTypeStats"/>): medians, the middle half of
/// the 5-year returns, and the median worst fall. Pure arithmetic; the nightly ranking supplies each fund's figures.
/// </summary>
public static class FundTypeFigures
{
    /// <summary>The worst fall is measured from here: the March 2020 crash and the falls of 2018 are inside.</summary>
    public static readonly DateOnly WorstFallFrom = new(2016, 1, 1);

    /// <summary>
    /// Only funds with NAVs from before this day count towards a type's worst fall, so each one went through the March
    /// 2020 crash: Nifty 50 index funds launched after it show a median fall of 16.5% against 37.9% for those that
    /// lived through it (7 Dec 2026), and a beginner reading the smaller number would be misled.
    /// </summary>
    public static readonly DateOnly WorstFallAliveBefore = new(2019, 7, 1);

    /// <summary>
    /// One fund's figures, fractions: its trailing CAGRs, volatility and worst fall with its dates (null when not known).
    /// </summary>
    public sealed record Fund(int SchemeCode, double? Return1y, double? Return3y, double? Return5y, double? Return10y, double? Volatility,
        DrawdownResult? Fall, WorstYear? Year = null)
    {
        public double? WorstFall => Fall?.MaxDrawdown;
    }

    /// <summary>A fund's worst 12 months in a row: the change (a fraction) from the NAV on <paramref name="Start"/> to the NAV on <paramref name="End"/>.</summary>
    public sealed record WorstYear(double Return, DateOnly Start, DateOnly End);

    /// <summary>
    /// The fund's worst 12 months in a row since <see cref="WorstFallFrom"/>: for every NAV day at least a year after
    /// the first NAV from then, the change from the last NAV on or before the same day a year earlier (within
    /// <see cref="NavSeries.ToleranceDays"/>, so a gap in the history is not read as a year), and the lowest of those.
    /// Null when the NAVs start on or after <see cref="WorstFallAliveBefore"/>, like the worst fall, or no year fits.
    /// </summary>
    /// <remarks>
    /// "Worst year" in the fund-type table: what someone who put money in on the worst day and took it out a year later
    /// got. A calendar year would hide a fall inside it (the Nifty 50 rose in 2020 after falling 38% in March).
    /// </remarks>
    public static WorstYear? WorstYearOf(NavSeries series)
    {
        if (series.IsEmpty || series.First >= WorstFallAliveBefore) return null;
        int from = series.IndexOnOrAfter(WorstFallFrom);
        if (from < 0) return null;
        WorstYear? worst = null;
        int start = from;
        for (int end = from; end < series.Count; end++)
        {
            var yearAgo = series[end].Date.AddYears(-1);
            if (yearAgo < series[from].Date) continue;
            while (start + 1 < series.Count && series[start + 1].Date <= yearAgo) start++;
            if (yearAgo.DayNumber - series[start].Date.DayNumber > NavSeries.ToleranceDays) continue;
            double change = series[end].Value / series[start].Value - 1;
            if (worst is null || change < worst.Return) worst = new WorstYear(change, series[start].Date, series[end].Date);
        }

        return worst;
    }

    /// <summary>
    /// The fund's largest fall from a running peak since <see cref="WorstFallFrom"/>, with the high, the low and the
    /// recovery; null when its NAVs start on or after <see cref="WorstFallAliveBefore"/>. A fall of 0 for a fund whose
    /// NAV never fell.
    /// </summary>
    public static DrawdownResult? WorstFallOf(NavSeries series)
    {
        if (series.IsEmpty || series.First >= WorstFallAliveBefore) return null;
        int from = series.IndexOnOrAfter(WorstFallFrom);
        return from < 0 ? null : FundAnalytics.Drawdown(series, from, null);
    }

    public static double? WorstFall(NavSeries series) => WorstFallOf(series)?.MaxDrawdown;

    /// <summary>
    /// The <paramref name="p"/>-th percentile (0 to 1) of the values, interpolating between the two nearest when it falls
    /// between them (Excel's PERCENTILE.INC): of 1, 2, 3, 4 the median is 2.5, the 25th 1.75, the 75th 3.25. Null for none.
    /// </summary>
    public static double? Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.Where(double.IsFinite).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return null;
        double h = (sorted.Length - 1) * Math.Clamp(p, 0, 1);
        int below = (int)Math.Floor(h);
        int above = Math.Min(below + 1, sorted.Length - 1);
        return sorted[below] + (h - below) * (sorted[above] - sorted[below]);
    }

    public static double? Median(IEnumerable<double> values) => Percentile(values, 0.5);

    private static List<double> Known(IEnumerable<double?> values) => values.Where(v => v is not null).Select(v => v!.Value).ToList();

    /// <summary>The type's row from its funds' figures.</summary>
    public static MutualFundTypeStats Compute(string typeId, IReadOnlyCollection<Fund> funds, DateOnly asOf, DateTime nowUtc)
    {
        var r1 = Known(funds.Select(f => f.Return1y));
        var r3 = Known(funds.Select(f => f.Return3y));
        var r5 = Known(funds.Select(f => f.Return5y));
        var r10 = Known(funds.Select(f => f.Return10y));
        var falls = Known(funds.Select(f => f.WorstFall));
        double? medianFall = Median(falls);
        var typical = medianFall is { } m
            ? funds.Where(f => f.Fall is not null).OrderBy(f => Math.Abs(f.Fall!.MaxDrawdown - m)).ThenBy(f => f.SchemeCode).First()
            : null;
        var years = funds.Where(f => f.Year is not null).ToList();
        double? medianYear = Median(years.Select(f => f.Year!.Return));
        var typicalYear = medianYear is { } y
            ? years.OrderBy(f => Math.Abs(f.Year!.Return - y)).ThenBy(f => f.SchemeCode).First().Year
            : null;
        var typicalMonth = typicalYear is { } ty ? MonthOf(ty.End) : (DateOnly?)null;
        var common = years
            .GroupBy(f => MonthOf(f.Year!.End))
            .Select(g => new { Month = g.Key, Funds = g.Count() })
            .OrderByDescending(g => g.Funds)
            .ThenByDescending(g => g.Month == typicalMonth)
            .ThenBy(g => g.Month)
            .FirstOrDefault();
        return new MutualFundTypeStats
        {
            TypeId = typeId,
            AsOfDate = asOf,
            Funds = funds.Count,
            Median1y = Median(r1),
            Funds1y = r1.Count,
            Median3y = Median(r3),
            Funds3y = r3.Count,
            Median5y = Median(r5),
            Funds5y = r5.Count,
            Median10y = Median(r10),
            Funds10y = r10.Count,
            Quartile1_5y = Percentile(r5, 0.25),
            Quartile3_5y = Percentile(r5, 0.75),
            Quartile1_10y = Percentile(r10, 0.25),
            Quartile3_10y = Percentile(r10, 0.75),
            MedianVolatility = Median(Known(funds.Select(f => f.Volatility))),
            WorstFall = medianFall,
            WorstFallFunds = falls.Count,
            WorstFallFrom = WorstFallFrom,
            WorstFallAliveBefore = WorstFallAliveBefore,
            TypicalFallScheme = typical?.SchemeCode,
            TypicalFall = typical?.Fall?.MaxDrawdown,
            TypicalFallPeak = typical?.Fall?.Peak,
            TypicalFallTrough = typical?.Fall?.Trough,
            TypicalFallRecovered = typical?.Fall?.Recovery,
            WorstYear = medianYear,
            WorstYearFunds = years.Count,
            WorstYearStart = typicalYear?.Start,
            WorstYearEnd = typicalYear?.End,
            WorstYearCommonMonth = common?.Month,
            WorstYearCommonFunds = common?.Funds ?? 0,
            ComputedUtc = nowUtc,
        };
    }

    private static DateOnly MonthOf(DateOnly day) => new(day.Year, day.Month, 1);
}
