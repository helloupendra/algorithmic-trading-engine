using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using static AlgoTrading.Infrastructure.Services.ChainMetrics.VolumeProfileMath;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The volume profile page's sessions, worked by hand: which future is read, which minutes belong to the cash session, the premium over the
/// index, and which days are sent.
/// </summary>
public class VolumeProfileMathTests
{
    private static readonly DateOnly Mon = new(2026, 12, 14), Tue = new(2026, 12, 15), Fri = new(2026, 12, 11);

    /// <summary>09:15 IST of that day, in UTC, plus <paramref name="minute"/> minutes.</summary>
    private static DateTime At(DateOnly day, int minute) => day.ToDateTime(new TimeOnly(3, 45), DateTimeKind.Utc).AddMinutes(minute);

    private static FutureRow Fut(string symbol, DateOnly day, int minute, decimal close, long volume)
        => new(symbol, At(day, minute), close - 1, close + 2, close - 3, close, volume);

    private static readonly Func<DateOnly, int> Cash = _ => CashMinutes;

    private static readonly DateTime Evening = At(Tue, 600); // 19:15 IST, after the session

    [Fact]
    public void Minutes_count_from_0915_ist()
    {
        Assert.Equal(0, MinuteOfSession(At(Mon, 0)));
        Assert.Equal(374, MinuteOfSession(At(Mon, 374)));
        Assert.Equal(-1, MinuteOfSession(At(Mon, -1)));
    }

    private static readonly Contract Dec = new("NSE:NIFTY26DECFUT", new(2026, 12, 29)), Jan = new("NSE:NIFTY27JANFUT", new(2027, 1, 25)), Feb = new("NSE:NIFTY27FEBFUT", new(2027, 2, 23));

    [Fact]
    public void The_future_read_is_the_nearest_not_expired()
    {
        Contract[] listed = [Feb, Jan, Dec];
        Assert.Equal(Dec, ContractOn(listed, "NIFTY", new(2026, 12, 24)));
        Assert.Equal(Dec, ContractOn(listed, "NIFTY", new(2026, 12, 29))); // its expiry day
        Assert.Equal(Jan, ContractOn(listed, "NIFTY", new(2026, 12, 30)));
        Assert.Null(ContractOn(listed, "NIFTY", new(2027, 3, 1)));
    }

    [Fact]
    public void Another_index_filed_under_the_same_name_is_not_taken()
    {
        var next50 = new Contract("NSE:NIFTYNXT5026DECFUT", new(2026, 12, 24));
        Assert.Equal(Dec, ContractOn([next50, Dec], "NIFTY", new(2026, 12, 23)));
    }

    /// <summary>One day high on both pages needs one contract on both: the footprint's rows come from the recorder's.</summary>
    [Fact]
    public void It_is_the_contract_the_footprints_recorder_takes()
    {
        Contract[] listed = [Dec, Jan, Feb];
        var futures = listed.Select((c, i) => new DhanDepth200Contract(c.Symbol, "NSE_FNO", i + 1, c.Expiry)).ToList();
        for (var day = new DateOnly(2026, 12, 21); day <= new DateOnly(2027, 1, 27); day = day.AddDays(1))
        {
            var plan = DhanDepth200Schedule.PlanOn(day, true, At(day, 0), At(day, 390), At(day, 375), futures)!;
            Assert.Equal(plan.Legs[0].Contract.Symbol, ContractOn(listed, "NIFTY", day)!.Symbol);
        }
    }

    [Fact]
    public void A_session_runs_to_the_futures_own_close()
    {
        var rows = new[] { Fut("F", Mon, 0, 26000m, 1), Fut("F", Mon, 380, 26100m, 1), Fut("F", Mon, 390, 26500m, 1), Fut("F", Tue, 380, 26200m, 1), Fut("F", Tue, 1, 26150m, 1) };
        var s = Sessions(rows, [], Tue, 6, d => d == Mon ? 390 : 375, Tue, Evening);

        Assert.Equal(new[] { 0, 380 }, s[0].Minutes);
        Assert.Equal(390, s[0].SessionMinutes);
        Assert.Equal(new[] { 1 }, s[1].Minutes);
        Assert.Equal(375, s[1].SessionMinutes);
        Assert.False(Sessions(rows, [], Mon, 6, _ => 390, Mon, At(Mon, 380))[^1].Complete);
        Assert.True(Sessions(rows, [], Mon, 6, _ => 390, Mon, At(Mon, 390))[^1].Complete);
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
        var s = Assert.Single(Sessions(rows, [], Mon, 6, Cash, Tue, Evening));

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

        Assert.Equal(10.5m, Assert.Single(Sessions(rows, index, Mon, 6, Cash, Tue, Evening)).Basis);
        Assert.Null(Assert.Single(Sessions(rows, [], Mon, 6, Cash, Tue, Evening)).Basis);
    }

    [Fact]
    public void The_last_sessions_up_to_the_day_asked_are_sent()
    {
        var rows = new[] { Fut("F", Fri, 0, 1m, 1), Fut("F", Mon, 0, 2m, 1), Fut("F", Tue, 0, 3m, 1) };

        Assert.Equal(new[] { Mon }, Sessions(rows, [], Mon, 1, Cash, Tue, Evening).Select(s => s.Date));
        Assert.Equal(new[] { Fri, Mon }, Sessions(rows, [], Mon, 6, Cash, Tue, Evening).Select(s => s.Date));
        Assert.Equal(new[] { Mon, Tue }, Sessions(rows, [], Tue, 2, Cash, Tue, Evening).Select(s => s.Date));
    }

    [Fact]
    public void Today_is_complete_only_once_the_cash_session_is_over()
    {
        var rows = new[] { Fut("F", Mon, 0, 1m, 1), Fut("F", Tue, 0, 2m, 1) };

        var during = Sessions(rows, [], Tue, 6, Cash, Tue, At(Tue, 200));
        Assert.True(during[0].Complete);
        Assert.False(during[1].Complete);
        Assert.True(Sessions(rows, [], Tue, 6, Cash, Tue, At(Tue, 375))[1].Complete);
    }

    [Fact]
    public void The_median_of_none_is_none()
    {
        Assert.Null(Median([]));
        Assert.Equal(2m, Median([3m, 1m, 2m]));
        Assert.Equal(2.5m, Median([4m, 1m, 2m, 3m]));
    }
}
