using AlgoTrading.Api.Services.Widget;
using AlgoTrading.Domain.ValueObjects;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The rules behind the price widgets: the market's state, the chip a still widget
/// shows instead of the word "closed", the weekly base, the closes read from
/// one-minute candles, and the device-key check. The prices are NIFTY 50's real
/// session closes from 19–27 Nov 2026 (24 Nov was a holiday).
/// </summary>
public class WidgetQuotesTests
{
    private static readonly TimeOnly Open = new(9, 15);

    private static MarketSessionInfo Session(DateTime ist, bool tradingDay = true, bool open = false, string? holiday = null) => new()
    {
        LocalNow = ist,
        IsTradingDay = tradingDay,
        IsMarketOpen = open,
        IsHoliday = holiday is not null,
        HolidayName = holiday,
    };

    private static readonly List<(DateOnly Date, decimal Close)> Nifty =
    [
        (new(2026, 11, 19), 25514.30m),
        (new(2026, 11, 20), 25800.60m),
        (new(2026, 11, 23), 25366.40m),
        (new(2026, 11, 25), 25819.25m),
        (new(2026, 11, 26), 25884.50m),
        (new(2026, 11, 27), 25607.20m),
    ];

    [Theory]
    [InlineData("2026-11-27 11:00", true, true, null, WidgetState.Open)]
    [InlineData("2026-11-27 09:05", true, false, null, WidgetState.Preopen)]
    [InlineData("2026-11-27 08:30", true, false, null, WidgetState.Evening)]
    [InlineData("2026-11-27 20:14", true, false, null, WidgetState.Evening)]
    [InlineData("2026-11-29 10:05", false, false, null, WidgetState.Weekend)]
    [InlineData("2026-11-24 11:00", false, false, "Prakash Gurpurb Sri Guru Nanak Dev", WidgetState.Holiday)]
    public void The_state_follows_the_session_calendar(string ist, bool tradingDay, bool open, string? holiday, WidgetState expected)
    {
        var session = Session(DateTime.Parse(ist), tradingDay, open, holiday);

        Assert.Equal(expected, WidgetQuotes.StateOf(session, Open));
    }

    [Fact]
    public void A_still_widget_names_the_session_its_prices_are_from_and_never_says_closed()
    {
        var friday = new DateOnly(2026, 11, 27);

        Assert.Null(WidgetQuotes.Chip(WidgetState.Open, friday, friday, null));
        Assert.Equal("Close", WidgetQuotes.Chip(WidgetState.Evening, friday, friday, null));
        Assert.Equal("Fri close", WidgetQuotes.Chip(WidgetState.Weekend, friday, new DateOnly(2026, 11, 29), null));
        Assert.Equal("Fri close", WidgetQuotes.Chip(WidgetState.Evening, friday, new DateOnly(2026, 11, 30), null));
        Assert.Equal("Guru Nanak Jayanti", WidgetQuotes.Chip(WidgetState.Holiday, new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 24), "Guru Nanak Jayanti"));
    }

    [Theory]
    [InlineData("Prakash Gurpurb Sri Guru Nanak Dev", "Guru Nanak Jayanti")]
    [InlineData("Diwali Laxmi Pujan", "Diwali")]
    [InlineData("Diwali-Balipratipada", "Diwali Balipratipada")]
    [InlineData("Mahatma Gandhi Jayanti", "Gandhi Jayanti")]
    [InlineData("Some New Occasion", "Some New Occasion")]
    public void Holiday_names_are_shortened_to_the_one_people_use(string official, string expected)
        => Assert.Equal(expected, WidgetQuotes.ShortHolidayName(official));

    [Fact]
    public void The_weekly_base_is_the_last_close_before_the_sessions_monday()
    {
        var weekBase = WidgetQuotes.WeekBase(Nifty, new DateOnly(2026, 11, 27));

        Assert.Equal((new DateOnly(2026, 11, 20), 25800.60m), weekBase);
    }

    [Theory]
    // Monday 30 Nov, after the close, before the night's archive wrote Monday's candles: still Monday.
    [InlineData("2026-11-30 20:45", true, "2026-11-30")]
    // A trading day before the pre-open: the last close the widget has (here Friday's).
    [InlineData("2026-12-01 07:00", true, "2026-11-27")]
    // A Saturday: the last close.
    [InlineData("2026-11-28 12:00", false, "2026-11-27")]
    public void After_the_close_the_session_is_today_even_before_its_candles_are_written(string ist, bool tradingDay, string expected)
    {
        var session = Session(DateTime.Parse(ist), tradingDay);
        var state = WidgetQuotes.StateOf(session, Open);

        var date = WidgetQuotes.SessionDate(state, session, Nifty.Select(c => c.Date));

        Assert.Equal(DateOnly.Parse(expected), date);
        if (date == DateOnly.FromDateTime(session.LocalNow))
            Assert.Equal("Close", WidgetQuotes.Chip(state, date, date, null));
    }

    [Fact]
    public void While_open_the_session_is_today()
    {
        var session = Session(new DateTime(2026, 11, 30, 11, 0, 0), open: true);

        Assert.Equal(new DateOnly(2026, 11, 30), WidgetQuotes.SessionDate(WidgetState.Open, session, Nifty.Select(c => c.Date)));
    }

    [Fact]
    public void The_day_change_is_against_the_close_before_the_session()
    {
        var previous = WidgetQuotes.CloseBefore(Nifty, new DateOnly(2026, 11, 27));

        Assert.Equal(25884.50m, previous);
        Assert.Equal(-1.07m, WidgetQuotes.Percent(25607.20m - previous, previous));
    }

    [Fact]
    public void A_holiday_reads_the_week_from_the_session_before_it()
    {
        // Tue 24 Nov: the week so far is Mon 23 Nov against Fri 20 Nov.
        var holidaySession = new DateOnly(2026, 11, 23);
        var weekBase = WidgetQuotes.WeekBase(Nifty, holidaySession)!.Value;

        Assert.Equal(-1.68m, WidgetQuotes.Percent(25366.40m - weekBase.Close, weekBase.Close));
    }

    [Fact]
    public void A_days_close_is_its_last_minute_inside_the_session_not_the_feeds_after_close_fill()
    {
        var minutes = new[]
        {
            (DateTime.Parse("2026-11-27 15:28"), 25610.00m),
            (DateTime.Parse("2026-11-27 15:29"), 25607.20m),
            (DateTime.Parse("2026-11-27 18:00"), 25607.20m + 50),   // flat candles keep coming after 15:30
            (DateTime.Parse("2026-11-26 15:29"), 25884.50m),
        };

        var closes = WidgetQuotes.DailyCloses(minutes);

        Assert.Equal([(new DateOnly(2026, 11, 26), 25884.50m), (new DateOnly(2026, 11, 27), 25607.20m)], closes);
    }

    [Fact]
    public void The_days_line_takes_the_last_minute_of_every_five()
    {
        var minutes = Enumerable.Range(0, 12)
            .Select(i => (DateTime.Parse("2026-11-27 09:15").AddMinutes(i), 100m + i))
            .Prepend((DateTime.Parse("2026-11-27 09:10"), 1m));   // pre-open minutes are not the session

        Assert.Equal([104m, 109m, 111m], WidgetQuotes.FiveMinuteCloses(minutes));
    }

    [Fact]
    public void Only_a_configured_key_of_full_length_opens_the_feed()
    {
        var keys = WidgetQuotes.ParseKeys(" mac-0123456789abcdefghijkl , short, pixel-0123456789abcdefghijkl ");

        Assert.Equal(2, keys.Count);
        Assert.True(WidgetQuotes.KeyMatches("pixel-0123456789abcdefghijkl", keys));
        Assert.False(WidgetQuotes.KeyMatches("pixel-0123456789abcdefghijkX", keys));
        Assert.False(WidgetQuotes.KeyMatches("short", WidgetQuotes.ParseKeys("short")));
        Assert.False(WidgetQuotes.KeyMatches(null, keys));
        Assert.False(WidgetQuotes.KeyMatches("anything-at-all-long-enough", []));
    }
}
