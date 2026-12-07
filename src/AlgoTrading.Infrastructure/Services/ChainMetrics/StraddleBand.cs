namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The straddle band: how far the index is likely to travel for the rest of the
/// session, set once a day at 09:30 IST from the at-the-money straddle.
/// </summary>
/// <remarks>
/// <para>
/// The rule is the one the desk's pre-registered study of 28 Nov 2026 fixed on
/// September 2024 to September 2026 and then tested once on August 2020 to
/// August 2024 (NIFTY's nearest weekly chain, 1-minute bars):
/// </para>
/// <code>
/// n    = sessions after today, up to and including the expiry session (0 on expiry day)
/// f    = the share of the session left at 09:30 = 360 / 375 = 0.96
/// E    = (ATM call + ATM put at 09:30) x sqrt(f / (f + n))
/// band = spot at 09:30 +/- 1.62 x E
/// </code>
/// <para>
/// E is the straddle's share of the variance left to expiry that falls in the
/// rest of today, each session counting the same. The band contained NIFTY's
/// furthest point for the rest of the day on 80.0% of development sessions and
/// 80.1% of the unseen years. Expiry days needed a wider multiple, 1.85 on
/// development and 1.97 on the unseen years; the wider band uses 1.97.
/// </para>
/// <para>
/// The inputs are read the way the study read them: the spot is the index's
/// 09:29 one-minute close, the ATM strike is the one nearest that spot, and each
/// leg is its last trade in the last capture at or before 09:30. It is
/// information about range, not a trade: on expiry days a straddle bought at
/// 09:30 and held to the close still lost on about six days in ten.
/// </para>
/// </remarks>
public static class StraddleBand
{
    /// <summary>The multiple that held on 80% of sessions in both periods.</summary>
    public const decimal Multiple = 1.62m;

    /// <summary>The expiry-day multiple from the unseen years (1.85 on development).</summary>
    public const decimal ExpiryDayMultiple = 1.97m;

    /// <summary>The share of a 375-minute session left at 09:30.</summary>
    public const double SessionShareAtSet = 360.0 / 375.0;

    /// <summary>When the band is set, IST.</summary>
    public static readonly TimeOnly SetAt = new(9, 30);

    /// <summary>The band for one day.</summary>
    /// <param name="Center">The index at 09:30.</param>
    /// <param name="ExpectedMove">E, in index points.</param>
    /// <param name="Upper">Center plus <see cref="Multiple"/> times E.</param>
    /// <param name="Lower">Center minus <see cref="Multiple"/> times E.</param>
    /// <param name="WideUpper">On expiry day, center plus <see cref="ExpiryDayMultiple"/> times E; else null.</param>
    /// <param name="WideLower">On expiry day, center minus <see cref="ExpiryDayMultiple"/> times E; else null.</param>
    public readonly record struct Band(
        decimal Center,
        decimal Straddle,
        int SessionsToExpiry,
        decimal ExpectedMove,
        decimal Upper,
        decimal Lower,
        decimal? WideUpper,
        decimal? WideLower);

    /// <summary>E: the straddle scaled to the rest of today.</summary>
    public static decimal ExpectedMove(decimal straddle, int sessionsToExpiry)
    {
        if (straddle <= 0 || sessionsToExpiry < 0) return 0m;
        double f = SessionShareAtSet;
        return straddle * (decimal)Math.Sqrt(f / (f + sessionsToExpiry));
    }

    /// <summary>The band from the 09:30 readings; null without a spot or a straddle.</summary>
    public static Band? From(decimal spotAtSet, decimal straddleAtSet, int sessionsToExpiry)
    {
        if (spotAtSet <= 0 || straddleAtSet <= 0 || sessionsToExpiry < 0) return null;
        decimal e = ExpectedMove(straddleAtSet, sessionsToExpiry);
        bool expiryDay = sessionsToExpiry == 0;
        return new Band(
            spotAtSet,
            straddleAtSet,
            sessionsToExpiry,
            e,
            spotAtSet + Multiple * e,
            spotAtSet - Multiple * e,
            expiryDay ? spotAtSet + ExpiryDayMultiple * e : null,
            expiryDay ? spotAtSet - ExpiryDayMultiple * e : null);
    }

    /// <summary>
    /// Trading sessions after <paramref name="day"/> up to and including
    /// <paramref name="expiry"/>, by the exchange calendar: 0 on expiry day.
    /// </summary>
    public static int SessionsToExpiry(DateOnly day, DateOnly expiry, Func<DateOnly, bool> isTradingDay)
    {
        int sessions = 0;
        for (var d = day.AddDays(1); d <= expiry; d = d.AddDays(1))
            if (isTradingDay(d)) sessions++;
        return sessions;
    }

    /// <summary>Which side of the band a price is on: +1 above the upper, -1 below the lower, 0 inside.</summary>
    public static int Side(Band band, decimal price) => price > band.Upper ? 1 : price < band.Lower ? -1 : 0;
}
