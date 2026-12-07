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
        DrawdownResult? Fall)
    {
        public double? WorstFall => Fall?.MaxDrawdown;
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
            ComputedUtc = nowUtc,
        };
    }
}
