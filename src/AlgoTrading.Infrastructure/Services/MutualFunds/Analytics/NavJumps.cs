using System.Globalization;

namespace AlgoTrading.Infrastructure.Services.MutualFunds.Analytics;

/// <summary>What a one-day NAV change that is not a market move is taken to be.</summary>
public enum NavJumpKind
{
    /// <summary>The ratio is a power of ten within <see cref="NavJumps.UnitTolerance"/>: the unit's face value changed (₹10 to ₹1,000).</summary>
    UnitChange,

    /// <summary>Any other ratio no market moves a NAV by in one day: a merger, a write-back, a bad value. Not computed across.</summary>
    Unexplained,
}

/// <summary>One stored NAV against the stored NAV before it, when the ratio is not a market move.</summary>
/// <param name="Factor">For a unit change, the power of ten the NAVs before <paramref name="Date"/> are multiplied by.</param>
public sealed record NavJump(DateOnly Before, double BeforeValue, DateOnly Date, double Value, double Ratio, NavJumpKind Kind, double Factor)
{
    private static readonly CultureInfo India = CultureInfo.GetCultureInfo("en-IN");

    private string Move =>
        $"AMFI's NAV went from ₹{BeforeValue.ToString("#,##0.####", India)} on {FundAnalytics.Day(Before)} to "
        + $"₹{Value.ToString("#,##0.####", India)} on {FundAnalytics.Day(Date)} ({Times(Ratio)})";

    /// <summary>The sentence a page shows for it.</summary>
    public string Note(bool debt) => Kind == NavJumpKind.UnitChange
        ? $"{Move}: the unit's face value changed, so the NAVs before {FundAnalytics.Day(Date)} are multiplied by "
          + $"{Factor.ToString("#,##0.####", India)} here and returns run across the change."
        : $"{Move}, more than {(debt && Ratio > 1 ? "a debt fund's NAV rises" : "a market moves a NAV")} in a day, so no return "
          + $"is computed across it: the NAVs used start on {FundAnalytics.Day(Date)}.";

    /// <summary>"×100.04", "×2.22", "×0.4978".</summary>
    public static string Times(double ratio) =>
        "×" + ratio.ToString(ratio >= 1 ? "#,##0.##" : "0.####", CultureInfo.InvariantCulture);
}

/// <summary>A scheme's NAVs made fit to compute returns on, and what was done to them.</summary>
/// <param name="Series">The NAVs with each unit change scaled out, from the last unexplained jump on.</param>
/// <param name="Jumps">Every jump found, oldest first.</param>
/// <param name="Cut">The last unexplained jump, where <paramref name="Series"/> starts; null when there is none.</param>
/// <param name="RawFirst">The first stored NAV day, before any cut; null for an empty series.</param>
public sealed record NavCheck(NavSeries Series, IReadOnlyList<NavJump> Jumps, NavJump? Cut, DateOnly? RawFirst, bool Debt)
{
    /// <summary>One sentence for each jump, oldest first.</summary>
    public IReadOnlyList<string> Notes => Jumps.Select(j => j.Note(Debt)).ToList();

    /// <summary>The newest jump's sentence: what a page with room for one line says. Null without a jump.</summary>
    public string? Headline => Jumps.Count == 0 ? null : (Cut ?? Jumps[^1]).Note(Debt);
}

/// <summary>
/// The one rule for NAV changes that are not market moves, used wherever a return is computed: the nightly ranking
/// (the explorer and the category places), the fund report, the comparison and the calculators (through the NAV
/// endpoint, which sends the jumps).
/// </summary>
/// <remarks>
/// <para>
/// AMFI's history carries a scheme's NAV as published, so when an AMC changes a unit's face value (₹10 to ₹1,000,
/// as many liquid and overnight funds did) the NAV jumps by a power of ten in a day. Read as a return, that made a
/// liquid fund's 10-year return 68% a year (Edelweiss Liquid ×100 on 2 Jul 2017, UTI Overnight ×100 on 3 May 2018,
/// ICICI Prudential Overnight ×10 on 17 Aug 2022).
/// </para>
/// <para>
/// A day's ratio (the NAV over the stored NAV before it, at most <see cref="MaxGapDays"/> earlier) within <see cref="UnitTolerance"/> of 10, 100, 1,000 or
/// 10,000, or of their inverses, is a unit change: every NAV before it is multiplied by that power of ten, which is
/// what a holder's units were converted at, so the value held runs on and returns are computed across it. Any other
/// ratio of <see cref="Rise"/> or more, or <see cref="Fall"/> or less, is not a market move (an equity fund's worst
/// day was about −13%); for a debt fund a rise of <see cref="DebtRise"/> or more is not one either. Such a jump is
/// not computed across: the NAVs used start on its day, and every period, example and figure that would span it says
/// so instead of showing a number. A debt fund's fall keeps the general bound, because a credit write-down is a real
/// loss and must show.
/// </para>
/// </remarks>
public static class NavJumps
{
    /// <summary>How far a ratio may be from a power of ten and still be a face-value change.</summary>
    public const double UnitTolerance = 0.03;

    /// <summary>A one-day rise no market gives.</summary>
    public const double Rise = 1.5;

    /// <summary>A one-day fall no market gives.</summary>
    public const double Fall = 0.5;

    /// <summary>A one-day rise no debt fund's NAV makes.</summary>
    public const double DebtRise = 1.1;

    /// <summary>
    /// The longest gap, in calendar days, between two stored NAVs still read as one move: over years a fund may
    /// well rise tenfold, so two NAVs further apart than a month are not compared.
    /// </summary>
    public const int MaxGapDays = 31;

    private static readonly double[] Powers = [10, 100, 1_000, 10_000, 0.1, 0.01, 0.001, 0.0001];

    /// <summary>What a one-day ratio is: a unit change (with its factor), an unexplained jump, or nothing (null).</summary>
    public static (NavJumpKind Kind, double Factor)? Classify(double ratio, bool debt)
    {
        foreach (double power in Powers)
        {
            if (Math.Abs(ratio / power - 1) <= UnitTolerance) return (NavJumpKind.UnitChange, power);
        }

        if (ratio >= Rise || ratio <= Fall || (debt && ratio >= DebtRise)) return (NavJumpKind.Unexplained, 1);
        return null;
    }

    /// <summary>The jumps in <paramref name="raw"/>, and the series with unit changes scaled out and cut at the last unexplained one.</summary>
    public static NavCheck Check(NavSeries raw, bool debt)
    {
        if (raw.Count < 2) return new NavCheck(raw, [], null, raw.IsEmpty ? null : raw.First, debt);

        var jumps = new List<(int Index, NavJump Jump)>();
        for (int i = 1; i < raw.Count; i++)
        {
            var (before, now) = (raw[i - 1], raw[i]);
            if (now.Date.DayNumber - before.Date.DayNumber > MaxGapDays) continue;
            double ratio = now.Value / before.Value;
            if (Classify(ratio, debt) is { } kind)
                jumps.Add((i, new NavJump(before.Date, before.Value, now.Date, now.Value, ratio, kind.Kind, kind.Factor)));
        }

        if (jumps.Count == 0) return new NavCheck(raw, [], null, raw.First, debt);

        // Scale from the newest NAV back, so today's NAV stays the one AMFI publishes.
        var points = new NavPoint[raw.Count];
        double factor = 1;
        int next = jumps.Count - 1;
        for (int i = raw.Count - 1; i >= 0; i--)
        {
            points[i] = new NavPoint(raw[i].Date, raw[i].Value * factor);
            while (next >= 0 && jumps[next].Index == i)
            {
                if (jumps[next].Jump.Kind == NavJumpKind.UnitChange) factor *= jumps[next].Jump.Factor;
                next--;
            }
        }

        var adjusted = new NavSeries(points);
        var cut = jumps.LastOrDefault(j => j.Jump.Kind == NavJumpKind.Unexplained);
        var series = cut.Jump is null ? adjusted : adjusted.From(cut.Index, cut.Jump.Note(debt));
        return new NavCheck(series, jumps.Select(j => j.Jump).ToList(), cut.Jump, raw.First, debt);
    }
}
