using AlgoTrading.Infrastructure.Services.ChainMetrics;
using static AlgoTrading.Infrastructure.Services.ChainMetrics.VolumeProfileMath;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The volume profile page's sessions, worked by hand: which future a day is
/// read from, which minutes belong to the cash session, the premium over the
/// index, and which days are sent.
/// </summary>
public class VolumeProfileMathTests
{
    private static readonly DateOnly Mon = new(2026, 12, 14), Tue = new(2026, 12, 15), Fri = new(2026, 12, 11);

    /// <summary>09:15 IST of that day, in UTC, plus <paramref name="minute"/> minutes.</summary>
    private static DateTime At(DateOnly day, int minute) => day.ToDateTime(new TimeOnly(3, 45), DateTimeKind.Utc).AddMinutes(minute);

    private static FutureRow Fut(string symbol, DateOnly day, int minute, decimal close, long volume)
        => new(symbol, At(day, minute), close - 1, close + 2, close - 3, close, volume);

    private static readonly DateTime Evening = At(Tue, 600); // 19:15 IST, after the session

    [Fact]
    public void Minutes_count_from_0915_ist()
    {
        Assert.Equal(0, MinuteOfSession(At(Mon, 0)));
        Assert.Equal(374, MinuteOfSession(At(Mon, 374)));
        Assert.Equal(-1, MinuteOfSession(At(Mon, -1)));
    }

    [Fact]
    public void Each_day_is_read_from_the_future_that_traded_most_that_day()
    {
        var rows = new[]
        {
            Fut("NSE:NIFTY26DECFUT", Fri, 0, 26000m, 900), Fut("NSE:NIFTY26DECFUT", Fri, 1, 26010m, 900),
            Fut("NSE:NIFTY27JANFUT", Fri, 0, 26200m, 100),
            // Monday the January contract is the busier one (the roll).
            Fut("NSE:NIFTY26DECFUT", Mon, 0, 25900m, 300),
            Fut("NSE:NIFTY27JANFUT", Mon, 0, 26100m, 700), Fut("NSE:NIFTY27JANFUT", Mon, 1, 26105m, 50),
        };
        var s = Sessions(rows, [], Mon, 6, Tue, Evening);

        Assert.Equal(2, s.Count);
        Assert.Equal(Fri, s[0].Date);
        Assert.Equal("NSE:NIFTY26DECFUT", s[0].FutureSymbol);
        Assert.Equal(new[] { 26000m, 26010m }, s[0].Close);
        Assert.Equal(Mon, s[1].Date);
        Assert.Equal("NSE:NIFTY27JANFUT", s[1].FutureSymbol);
        Assert.Equal(new long[] { 700, 50 }, s[1].Volume);
    }

    [Fact]
    public void Only_the_cash_session_is_kept_in_minute_order_and_a_negative_volume_counts_as_none()
    {
        var rows = new[]
        {
            Fut("F", Mon, 375, 26050m, 10), // 15:30, after the cash close
            Fut("F", Mon, 2, 26020m, -5),
            Fut("F", Mon, -1, 25990m, 10),  // 09:14, before the open
            Fut("F", Mon, 0, 26000m, 40),
        };
        var s = Assert.Single(Sessions(rows, [], Mon, 6, Tue, Evening));

        Assert.Equal(new[] { 0, 2 }, s.Minutes);
        Assert.Equal(new long[] { 40, 0 }, s.Volume);
        Assert.Equal(new[] { 25997m, 26017m }, s.Low);
        Assert.Equal(At(Mon, 2), s.LastBarUtc);
    }

    [Fact]
    public void The_premium_is_the_median_gap_over_the_minutes_both_have()
    {
        var rows = new[] { Fut("F", Mon, 0, 26100m, 1), Fut("F", Mon, 1, 26102m, 1), Fut("F", Mon, 2, 26104m, 1) };
        // Index at minutes 0 and 1 only: gaps 10 and 11, median 10.5.
        var index = new[] { new IndexRow(At(Mon, 0), 26090m), new IndexRow(At(Mon, 1), 26091m) };

        Assert.Equal(10.5m, Assert.Single(Sessions(rows, index, Mon, 6, Tue, Evening)).Basis);
        Assert.Null(Assert.Single(Sessions(rows, [], Mon, 6, Tue, Evening)).Basis);
    }

    [Fact]
    public void The_last_sessions_up_to_the_day_asked_are_sent()
    {
        var rows = new[] { Fut("F", Fri, 0, 1m, 1), Fut("F", Mon, 0, 2m, 1), Fut("F", Tue, 0, 3m, 1) };

        Assert.Equal(new[] { Mon }, Sessions(rows, [], Mon, 1, Tue, Evening).Select(s => s.Date));
        Assert.Equal(new[] { Fri, Mon }, Sessions(rows, [], Mon, 6, Tue, Evening).Select(s => s.Date));
        Assert.Equal(new[] { Mon, Tue }, Sessions(rows, [], Tue, 2, Tue, Evening).Select(s => s.Date));
    }

    [Fact]
    public void Today_is_complete_only_once_the_cash_session_is_over()
    {
        var rows = new[] { Fut("F", Mon, 0, 1m, 1), Fut("F", Tue, 0, 2m, 1) };

        var during = Sessions(rows, [], Tue, 6, Tue, At(Tue, 200));
        Assert.True(during[0].Complete);
        Assert.False(during[1].Complete);
        Assert.True(Sessions(rows, [], Tue, 6, Tue, At(Tue, 375))[1].Complete);
    }

    [Fact]
    public void The_median_of_none_is_none()
    {
        Assert.Null(Median([]));
        Assert.Equal(2m, Median([3m, 1m, 2m]));
        Assert.Equal(2.5m, Median([4m, 1m, 2m, 3m]));
    }
}
