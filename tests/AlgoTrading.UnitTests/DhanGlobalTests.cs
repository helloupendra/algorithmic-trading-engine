using System.Reflection;
using AlgoTrading.Api.Services;
using AlgoTrading.Api.Services.AiVoice;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.LiveData;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Domain.ValueObjects;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AlgoTrading.UnitTests;

/// <summary>
/// The US stocks recorder's API side: the US calendar and its daylight saving,
/// the night window and its guard against the Indian day, what is subscribed,
/// how bars and sessions are stored, and the overnight line the morning says.
/// </summary>
/// <remarks>
/// The holidays and early closes are checked against NYSE's published calendars
/// for 2026 and 2027. The live session read on 4 Dec 2026 (SPY, QQQ, INDY) is
/// the night the store and overnight tests use.
/// </remarks>
public class DhanGlobalTests
{
    private static DateTime Utc(int y, int m, int d, int h, int mi, int s = 0) => new(y, m, d, h, mi, s, DateTimeKind.Utc);

    private static DateTime Ist(int y, int m, int d, int h, int mi) => Utc(y, m, d, h, mi).AddMinutes(-330);

    // ---------- the US calendar ----------

    [Theory]
    [InlineData(2026, 1, 1, "New Year's Day")]
    [InlineData(2026, 1, 19, "Martin Luther King Jr. Day")]
    [InlineData(2026, 2, 16, "Washington's Birthday")]
    [InlineData(2026, 4, 3, "Good Friday")]
    [InlineData(2026, 5, 25, "Memorial Day")]
    [InlineData(2026, 6, 19, "Juneteenth")]
    [InlineData(2026, 7, 3, "Independence Day")]      // 4 July is a Saturday: kept on the Friday
    [InlineData(2026, 9, 7, "Labor Day")]
    [InlineData(2026, 11, 26, "Thanksgiving")]
    [InlineData(2026, 12, 25, "Christmas")]
    [InlineData(2027, 1, 1, "New Year's Day")]
    [InlineData(2027, 3, 26, "Good Friday")]
    [InlineData(2027, 6, 18, "Juneteenth")]           // a Saturday's, on the Friday
    [InlineData(2027, 7, 5, "Independence Day")]      // a Sunday's, on the Monday
    [InlineData(2027, 11, 25, "Thanksgiving")]
    [InlineData(2027, 12, 24, "Christmas")]           // a Saturday's, on the Friday
    public void The_nyse_holidays_come_from_the_rules(int y, int m, int d, string name)
    {
        Assert.Equal(name, UsEquityCalendar.HolidayOn(new DateOnly(y, m, d)));
        Assert.Null(UsEquityCalendar.SessionOn(new DateOnly(y, m, d)));
    }

    [Theory]
    [InlineData(2027, 12, 31)]   // 1 Jan 2028 is a Saturday: New Year's Day is not kept on the Friday
    [InlineData(2026, 12, 4)]
    [InlineData(2026, 7, 2)]
    [InlineData(2026, 4, 6)]     // Easter Monday trades
    public void Other_weekdays_trade(int y, int m, int d)
    {
        Assert.Null(UsEquityCalendar.HolidayOn(new DateOnly(y, m, d)));
        Assert.NotNull(UsEquityCalendar.SessionOn(new DateOnly(y, m, d)));
    }

    [Theory]
    [InlineData(2026, 11, 27, true)]    // the day after Thanksgiving
    [InlineData(2026, 12, 24, true)]    // a Thursday
    [InlineData(2025, 7, 3, true)]      // a Thursday
    [InlineData(2026, 7, 2, false)]     // 3 July 2026 is the holiday itself
    [InlineData(2027, 12, 23, false)]   // 24 Dec 2027 is Christmas kept on the Friday
    [InlineData(2026, 12, 23, false)]
    public void Early_closes_are_at_13_00(int y, int m, int d, bool early)
    {
        var session = UsEquityCalendar.SessionOn(new DateOnly(y, m, d))!;
        Assert.Equal(early, session.EarlyClose);
        Assert.Equal(early ? 13 : 16, TimeZoneInfo.ConvertTimeFromUtc(session.CloseUtc, UsEquityCalendar.NewYork).Hour);
    }

    [Theory]
    [InlineData(2024, 3, 31)]
    [InlineData(2025, 4, 20)]
    [InlineData(2026, 4, 5)]
    [InlineData(2027, 3, 28)]
    public void Easter_is_where_the_churches_put_it(int y, int m, int d)
        => Assert.Equal(new DateOnly(y, m, d), UsEquityCalendar.EasterSunday(y));

    [Theory]
    // Winter (EST): 09:30-16:00 New York is 20:00-02:30 IST.
    [InlineData(2026, 3, 6, 14, 30, 21, 0)]
    // The US moved its clocks on Sunday 8 Mar 2026; India did not: 19:00-01:30 IST.
    [InlineData(2026, 3, 9, 13, 30, 20, 0)]
    [InlineData(2026, 10, 30, 13, 30, 20, 0)]
    // Back on Sunday 1 Nov 2026.
    [InlineData(2026, 11, 2, 14, 30, 21, 0)]
    [InlineData(2026, 12, 3, 14, 30, 21, 0)]
    public void The_session_follows_new_yorks_daylight_saving(int y, int m, int d, int openH, int openM, int closeH, int closeM)
    {
        var session = UsEquityCalendar.SessionOn(new DateOnly(y, m, d))!;
        Assert.Equal(Utc(y, m, d, openH, openM), session.OpenUtc);
        Assert.Equal(Utc(y, m, d, closeH, closeM), session.CloseUtc);
    }

    // ---------- the night window ----------

    [Fact]
    public void The_window_is_five_minutes_before_the_open_to_ten_after_the_close_in_ist_winter_and_summer()
    {
        var winter = DhanGlobalSchedule.WindowFor(UsEquityCalendar.SessionOn(new DateOnly(2026, 12, 3)))!;
        Assert.Equal(Ist(2026, 12, 3, 19, 55), winter.ConnectUtc);
        Assert.Equal(Ist(2026, 12, 4, 2, 40), winter.DisconnectUtc);

        var summer = DhanGlobalSchedule.WindowFor(UsEquityCalendar.SessionOn(new DateOnly(2026, 7, 1)))!;
        Assert.Equal(Ist(2026, 7, 1, 18, 55), summer.ConnectUtc);
        Assert.Equal(Ist(2026, 7, 2, 1, 40), summer.DisconnectUtc);

        var early = DhanGlobalSchedule.WindowFor(UsEquityCalendar.SessionOn(new DateOnly(2026, 11, 27)))!;
        Assert.Equal(Ist(2026, 11, 27, 23, 40), early.DisconnectUtc);
    }

    [Fact]
    public void No_session_of_two_years_puts_the_socket_in_the_indian_day()
    {
        int sessions = 0;
        for (var day = new DateOnly(2026, 1, 1); day <= new DateOnly(2027, 12, 31); day = day.AddDays(1))
        {
            var session = UsEquityCalendar.SessionOn(day);
            if (session is null) continue;
            var window = DhanGlobalSchedule.WindowFor(session);
            Assert.NotNull(window);
            Assert.False(DhanGlobalSchedule.TouchesIndianDay(window.ConnectUtc, window.DisconnectUtc), $"{day}");
            sessions++;
        }

        Assert.InRange(sessions, 2 * 248, 2 * 254);
    }

    [Fact]
    public void A_session_that_would_touch_the_indian_day_gets_no_window_at_all()
    {
        // As if the hours or the zone data were wrong: 09:30 New York read as 09:30 IST.
        var wrong = new UsEquitySession(new DateOnly(2026, 12, 3), Ist(2026, 12, 3, 9, 30), Ist(2026, 12, 3, 16, 0), false);
        Assert.Null(DhanGlobalSchedule.WindowFor(wrong));
    }

    [Theory]
    [InlineData(8, 30, 8, 31, true)]
    [InlineData(16, 29, 17, 0, true)]
    [InlineData(2, 40, 8, 30, false)]   // up to the band's start
    [InlineData(16, 30, 23, 0, false)]  // from its end
    public void The_indian_day_is_08_30_to_16_30_ist(int fromH, int fromM, int untilH, int untilM, bool touches)
        => Assert.Equal(touches, DhanGlobalSchedule.TouchesIndianDay(Ist(2026, 12, 4, fromH, fromM), Ist(2026, 12, 4, untilH, untilM)));

    [Fact]
    public void A_stretch_longer_than_a_day_or_across_midnight_cannot_slip_past()
    {
        Assert.True(DhanGlobalSchedule.TouchesIndianDay(Ist(2026, 12, 3, 20, 0), Ist(2026, 12, 5, 2, 0)));
        Assert.True(DhanGlobalSchedule.TouchesIndianDay(Ist(2026, 12, 4, 23, 0), Ist(2026, 12, 5, 9, 0)));
        Assert.False(DhanGlobalSchedule.TouchesIndianDay(Ist(2026, 12, 4, 23, 0), Ist(2026, 12, 5, 2, 0)));
    }

    [Theory]
    [InlineData(2026, 12, 3, 20, 23, "2026-12-03")]   // in the session (01:53 IST on the 4th)
    [InlineData(2026, 12, 4, 3, 15, "2026-12-04")]    // 08:45 IST: the coming night
    [InlineData(2026, 12, 3, 21, 9, "2026-12-03")]    // the last minute of the window
    public void The_window_at_a_moment_is_the_one_on_or_the_next(int y, int m, int d, int h, int mi, string session)
        => Assert.Equal(DateOnly.Parse(session), DhanGlobalSchedule.WindowAt(Utc(y, m, d, h, mi))!.Session.Date);

    [Fact]
    public void A_weekend_or_a_holiday_has_no_window()
    {
        Assert.Null(DhanGlobalSchedule.WindowAt(Utc(2026, 12, 5, 12, 0)));      // Saturday
        Assert.Null(DhanGlobalSchedule.WindowAt(Utc(2026, 12, 25, 15, 0)));     // Christmas
        Assert.Null(DhanGlobalSchedule.WindowAt(Utc(2026, 12, 4, 21, 10)));     // Friday's window just ended
    }

    // ---------- when to start ----------

    private static readonly DhanGlobalWindow Tonight = DhanGlobalSchedule.WindowFor(UsEquityCalendar.SessionOn(new DateOnly(2026, 12, 3)))!;
    private static readonly DateOnly Night = Tonight.Session.Date;

    [Theory]
    [InlineData(19, 54, false)]
    [InlineData(19, 55, true)]
    [InlineData(23, 0, true)]
    public void It_starts_inside_the_window(int h, int mi, bool due)
        => Assert.Equal(due, DhanGlobalSchedule.Due(Ist(2026, 12, 3, h, mi), Tonight, DhanGlobalNight.None(Night)));

    [Theory]
    [InlineData(2, 37, true)]
    [InlineData(2, 38, false)]   // too late to be worth a socket
    [InlineData(2, 40, false)]
    public void Not_in_the_last_two_minutes(int h, int mi, bool due)
        => Assert.Equal(due, DhanGlobalSchedule.Due(Ist(2026, 12, 4, h, mi), Tonight, DhanGlobalNight.None(Night)));

    [Fact]
    public void One_process_at_a_time_a_bounded_number_a_night_and_none_once_stopped()
    {
        var now = Ist(2026, 12, 3, 22, 0);
        Assert.False(DhanGlobalSchedule.Due(now, Tonight, new DhanGlobalNight(Night, 1, now.AddHours(-1), Running: true, Stopped: false)));
        Assert.False(DhanGlobalSchedule.Due(now, Tonight, new DhanGlobalNight(Night, 1, now.AddHours(-1), Running: false, Stopped: true)));
        Assert.False(DhanGlobalSchedule.Due(now, Tonight, new DhanGlobalNight(Night, DhanGlobalSchedule.MaxStartsPerNight, now.AddHours(-1), false, false)));
        Assert.False(DhanGlobalSchedule.Due(now, Tonight, new DhanGlobalNight(Night.AddDays(-1), 0, null, false, false)));
    }

    [Fact]
    public void A_failed_start_waits_1_2_4_8_16_minutes()
    {
        Assert.Equal([1, 2, 4, 8, 16, 16], Enumerable.Range(1, 6).Select(s => (int)DhanGlobalSchedule.RetryAfter(s).TotalMinutes));
        var now = Ist(2026, 12, 3, 22, 0);
        Assert.False(DhanGlobalSchedule.Due(now, Tonight, new DhanGlobalNight(Night, 2, now.AddSeconds(-119), false, false)));
        Assert.True(DhanGlobalSchedule.Due(now, Tonight, new DhanGlobalNight(Night, 2, now.AddSeconds(-120), false, false)));
    }

    [Fact]
    public void Never_due_at_any_minute_of_the_indian_day_on_any_day_of_a_month_in_either_season()
    {
        foreach (var month in new[] { (2026, 7), (2026, 12) })
        {
            for (int d = 1; d <= 30; d++)
            {
                for (var t = new TimeOnly(8, 30); t < new TimeOnly(16, 30); t = t.AddMinutes(1))
                {
                    var now = Ist(month.Item1, month.Item2, d, t.Hour, t.Minute);
                    var window = DhanGlobalSchedule.WindowAt(now);
                    if (window is null) continue;
                    Assert.False(DhanGlobalSchedule.Due(now, window, DhanGlobalNight.None(window.Session.Date)), $"{now:u}");
                }
            }
        }
    }

    [Theory]
    [InlineData(0, DhanGlobalExit.Recorded)]
    [InlineData(3, DhanGlobalExit.NothingStreamed)]
    [InlineData(4, DhanGlobalExit.Refused)]
    [InlineData(5, DhanGlobalExit.Busy)]
    [InlineData(6, DhanGlobalExit.NotAllowed)]
    [InlineData(1, DhanGlobalExit.Failed)]
    [InlineData(null, DhanGlobalExit.Failed)]
    public void The_exit_codes_match_the_recorder(int? code, DhanGlobalExit exit)
        => Assert.Equal(exit, DhanGlobalSchedule.ReadExit(code));

    [Theory]
    [InlineData(DhanGlobalExit.Recorded, true)]
    [InlineData(DhanGlobalExit.NothingStreamed, true)]
    [InlineData(DhanGlobalExit.Refused, true)]
    [InlineData(DhanGlobalExit.NotAllowed, true)]
    [InlineData(DhanGlobalExit.Busy, false)]
    [InlineData(DhanGlobalExit.Failed, false)]
    public void A_night_stops_only_when_another_start_would_repeat_it(DhanGlobalExit exit, bool stopped)
    {
        var state = new DhanGlobalState();
        state.Started(Night, Ist(2026, 12, 3, 19, 55));
        Assert.True(state.Night(Night).Running);
        state.Ended(Night, Ist(2026, 12, 3, 20, 30), exit, "outcome");
        Assert.Equal((false, stopped, 1), (state.Night(Night).Running, state.Night(Night).Stopped, state.Night(Night).Starts));
        Assert.Equal(0, state.Night(Night.AddDays(1)).Starts);     // the next night starts afresh
    }

    [Fact]
    public void A_notice_is_said_once_a_night()
    {
        var state = new DhanGlobalState();
        Assert.True(state.FirstTime(Night, "nothing"));
        Assert.False(state.FirstTime(Night, "nothing"));
        Assert.True(state.FirstTime(Night, "refused"));
        Assert.True(state.FirstTime(Night.AddDays(1), "nothing"));
    }

    [Fact]
    public void The_command_line_is_the_recorders()
    {
        Assert.Equal(
            ["-m", "market_data.live.dhan_global", "--session", "2026-12-03", "--open", "2026-12-03T14:30:00Z",
             "--close", "2026-12-03T21:00:00Z", "--until", "2026-12-03T21:10:00Z"],
            DhanGlobalCommand.Arguments(Tonight));
    }

    // ---------- what is subscribed ----------

    private const string Master = """
        EXCHANGE,SEGMENT,SCRIP_CODE,ISIN_CODE,SYMBOL,SYMBOL_NAME,EXCH_SYMBOL,CUSTOM_SYMBOL,TRADING_SYMBOL,FRACTION,CUSTOM_EXCH,INSTRUMENT_NAME,TICK_SIZE,LOT_SIZE,UPPER_LIMIT,LOWER_LIMIT,UPDATE_DATE
        INX,E,10009619,US78462F1030,SPY,STATE STREET SPDR S&P 500 ETF,SPY,SPDR S&P 500 ETF,SPY,true,NYSE Arca,EQUITY,0.05,1.0,960.5,517.2,2026-11-20 15:55:39.000000
        INX,E,10002152,US75526L8607,COPY,"TWEEDY, BROWNE INSIDER + VALUE ETF",COPY,"Tweedy, Browne Insider + Value ETF",COPY,true,NYSE Arca,EQUITY,0.05,1.0,19.8,10.6,2026-11-20 15:55:39.000000
        INX,E,10005221,US4642895290,INDY,ISHARES TRUST INDIA 50 ETF,INDY,iShares India 50 ETF,INDY,true,NASDAQ,EQUITY,0.05,1.0,61.4,33.0,2026-11-20 15:55:39.000000
        NSE,E,2885,INE002A01018,RELIANCE,RELIANCE INDUSTRIES,RELIANCE,Reliance,RELIANCE,false,NSE,EQUITY,0.05,1.0,1,1,2026-11-20 15:55:39.000000
        INX,E,notanid,US0000000000,BAD,BAD ROW,BAD,Bad,BAD,false,NYSE,EQUITY,0.05,1.0,1,1,2026-11-20 15:55:39.000000
        """;

    [Fact]
    public void Dhans_us_list_is_read_by_ticker_with_quoted_commas_and_only_its_inx_equity_rows()
    {
        var listings = DhanUsScripMaster.Parse(new StringReader(Master));
        Assert.Equal(["COPY", "INDY", "SPY"], listings.Keys.Order().ToArray());
        Assert.Equal(new DhanUsListing("COPY", 10002152, "NYSE Arca", "TWEEDY, BROWNE INSIDER + VALUE ETF"), listings["COPY"]);
        Assert.Equal(10009619, listings["spy"].SecurityId);
    }

    [Fact]
    public void A_pick_dhan_does_not_list_is_named_not_guessed()
    {
        var (found, missing) = DhanUsScripMaster.Match(DhanGlobalCatalogue.Picks, DhanUsScripMaster.Parse(new StringReader(Master)));
        Assert.Equal(["INDY", "SPY"], found.Select(f => f.Pick.Ticker).Order().ToArray());
        Assert.Contains(missing, p => p.Ticker == "INFY");
        Assert.Equal(DhanGlobalCatalogue.Picks.Count - 2, missing.Count);
    }

    [Fact]
    public void The_catalogue_pairs_each_adr_with_its_nse_share_and_ratio_and_each_india_fund_with_an_index()
    {
        Assert.Equal(DhanGlobalCatalogue.Picks.Count, DhanGlobalCatalogue.Picks.Select(p => p.Ticker).Distinct().Count());
        var ratios = DhanGlobalCatalogue.Picks.Where(p => p.Role == DhanGlobalRoles.Adr).ToDictionary(p => p.Ticker, p => (p.NseSymbol, p.NseSharesPerUnit));
        Assert.Equal(("NSE:INFY-EQ", 1m), ratios["INFY"]);
        Assert.Equal(("NSE:WIPRO-EQ", 1m), ratios["WIT"]);
        Assert.Equal(("NSE:HDFCBANK-EQ", 3m), ratios["HDB"]);
        Assert.Equal(("NSE:ICICIBANK-EQ", 2m), ratios["IBN"]);
        Assert.Equal(("NSE:DRREDDY-EQ", 1m), ratios["RDY"]);
        Assert.All(DhanGlobalCatalogue.Picks.Where(p => p.Role == DhanGlobalRoles.IndiaFund), p => Assert.Equal(DhanGlobalCatalogue.Nifty50, p.NseSymbol));
        Assert.All(DhanGlobalCatalogue.Picks.Where(p => p.Role == DhanGlobalRoles.UsContext), p => Assert.Null(p.NseSymbol));
        Assert.True(DhanGlobalCatalogue.Picks.Count(p => p.Role == DhanGlobalRoles.UsContext) >= 6);
    }

    // ---------- what is stored ----------

    private static readonly DateOnly Session = new(2026, 12, 3);
    private static readonly DateTime StoredAt = Utc(2026, 12, 3, 20, 30);
    private static readonly DateTime Minute = Utc(2026, 12, 3, 20, 23);

    private static DhanGlobalBarIn Bar(decimal open = 738.50m, decimal high = 739.00m, decimal low = 738.20m, decimal close = 739.00m,
        DateTime? start = null, DateTime? lastTrade = null, int updates = 3, long volume = 25_844_603, string ticker = "SPY") =>
        new(10009619, ticker, start ?? Minute, open, high, low, close, volume, updates, lastTrade ?? Minute.AddSeconds(40), (lastTrade ?? Minute.AddSeconds(40)).AddMilliseconds(400));

    private static void Refused(DhanGlobalBatch batch, string message)
    {
        var ex = Assert.Throws<DhanGlobalBatchException>(() => DhanGlobalStore.ToRows(batch, StoredAt));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void A_batch_that_does_not_validate_is_refused_whole()
    {
        Refused(new DhanGlobalBatch(Session, [Bar(start: Minute.AddSeconds(30))], null), "whole minute");
        Refused(new DhanGlobalBatch(Session, [Bar(start: Utc(2026, 12, 4, 15, 0))], null), "not in the session");
        Refused(new DhanGlobalBatch(Session, [Bar(high: 738.0m)], null), "low ≤ open, close ≤ high");
        Refused(new DhanGlobalBatch(Session, [Bar(updates: 0)], null), "updates at least 1");
        Refused(new DhanGlobalBatch(Session, [Bar(), Bar()], null), "the same listing and minute");
        Refused(new DhanGlobalBatch(Session, [Bar(ticker: "AVERYLONGTICKERNAME")], null), "longer than 16");
        Refused(new DhanGlobalBatch(new DateOnly(2026, 11, 1), [Bar()], null), "not a recent New York date");
        Refused(new DhanGlobalBatch(Session, null, [new(10009619, "SPY", PrevClose: 0m)]), "zero or negative");
        Refused(new DhanGlobalBatch(Session, null, [new(10009619, "SPY"), new(10009619, "SPY")]), "the same listing as an earlier session");
    }

    [Fact]
    public void A_session_takes_its_nse_pairing_from_the_catalogue()
    {
        var (_, sessions) = DhanGlobalStore.ToRows(new DhanGlobalBatch(Session, null,
            [new(10005221, "indy", PrevClose: 47.28m, Close: 47.0570m), new(10009619, "SPY", PrevClose: 738.86m)]), StoredAt);
        Assert.Equal(("INDY", DhanGlobalRoles.IndiaFund, DhanGlobalCatalogue.Nifty50), (sessions[0].Ticker, sessions[0].Role, sessions[0].NseSymbol));
        Assert.Equal((DhanGlobalRoles.UsContext, (string?)null), (sessions[1].Role, sessions[1].NseSymbol));
    }

    [Fact]
    public void A_minute_posted_twice_or_by_a_second_process_is_merged_never_doubled()
    {
        var stored = DhanGlobalStore.ToRows(new DhanGlobalBatch(Session, [Bar()], null), StoredAt).Bars[0];
        // The process started again in that minute: it saw only the end of it.
        var later = DhanGlobalStore.ToRows(new DhanGlobalBatch(Session,
            [Bar(open: 739.10m, high: 739.40m, low: 739.05m, close: 739.30m, lastTrade: Minute.AddSeconds(58), updates: 2, volume: 25_900_000)], null), StoredAt).Bars[0];

        DhanGlobalStore.Merge(stored, later);
        Assert.Equal((738.50m, 739.40m, 738.20m, 739.30m, 25_900_000L, 3), (stored.Open, stored.High, stored.Low, stored.Close, stored.DayVolume, stored.Updates));

        var again = DhanGlobalStore.ToRows(new DhanGlobalBatch(Session, [Bar()], null), StoredAt).Bars[0];
        DhanGlobalStore.Merge(stored, again);       // an older post again: the later close stays
        Assert.Equal((739.30m, Minute.AddSeconds(58)), (stored.Close, stored.LastTradeUtc));
    }

    [Fact]
    public void A_session_fills_in_what_was_not_known_and_follows_the_later_trade()
    {
        var first = DhanGlobalStore.ToRows(new DhanGlobalBatch(Session, null,
            [new(10009619, "SPY", PrevClose: 738.86m, Open: 733.10m, High: 740.735m, Low: 732.98m, Close: 738.687m,
                FirstTradeUtc: Utc(2026, 12, 3, 14, 30), LastTradeUtc: Utc(2026, 12, 3, 20, 23, 51), DayVolume: 25_844_603,
                UpperCircuit: 960.518m, TradeTimeReading: "ist")]), StoredAt).Sessions[0];
        var later = DhanGlobalStore.ToRows(new DhanGlobalBatch(Session, null,
            [new(10009619, "SPY", High: 741.20m, Low: 735.00m, Close: 740.10m, FirstTradeUtc: Utc(2026, 12, 3, 20, 30),
                LastTradeUtc: Utc(2026, 12, 3, 21, 0), DayVolume: 61_000_000, DhanClose: 740.10m, DhanOhlcReceivedUtc: Utc(2026, 12, 3, 21, 2))]),
            StoredAt.AddMinutes(40)).Sessions[0];

        DhanGlobalStore.Merge(first, later);

        Assert.Equal((738.86m, 733.10m, 741.20m, 732.98m, 740.10m), (first.PrevClose, first.Open, first.High, first.Low, first.Close));
        Assert.Equal((Utc(2026, 12, 3, 14, 30), Utc(2026, 12, 3, 21, 0), 61_000_000L), (first.FirstTradeUtc, first.LastTradeUtc, first.DayVolume));
        Assert.Equal((960.518m, 740.10m, "ist"), (first.UpperCircuit, first.DhanClose, first.TradeTimeReading));
    }

    [Fact]
    public async Task Stored_twice_the_night_has_one_bar_a_minute_and_one_session()
    {
        await using var db = MarketIntelligenceTestKit.Db();
        var store = new DhanGlobalStore(db);
        var batch = new DhanGlobalBatch(Session, [Bar(), Bar(start: Minute.AddMinutes(1), lastTrade: Minute.AddMinutes(1).AddSeconds(5))],
            [new(10009619, "SPY", PrevClose: 738.86m, Close: 739.00m, LastTradeUtc: Minute.AddMinutes(1).AddSeconds(5))]);

        Assert.Equal((2, 1), await store.StoreAsync(batch, StoredAt));
        Assert.Equal((2, 1), await store.StoreAsync(batch, StoredAt));     // the answer was lost: posted again

        var counts = await store.CountsAsync(Session);
        Assert.Equal((2, 1, 1, Minute, Minute.AddMinutes(1)), (counts.Bars, counts.Listings, counts.Sessions, counts.FirstBarUtc, counts.LastBarUtc));
        Assert.Equal(2, (await store.BarsAsync("spy", Session)).Count);
        Assert.Equal(Session, await store.LatestSessionAsync(Session.AddDays(3)));
        Assert.Empty(await store.ChunkSizesAsync());        // not TimescaleDB
    }

    // ---------- the overnight line ----------

    private static DhanGlobalSession Row(string ticker, decimal? prev, decimal? close)
    {
        var pick = DhanGlobalCatalogue.ByTicker(ticker);
        long id = ticker switch { "SPY" => 10009619, "QQQ" => 10008402, "INDY" => 10005221, "AAPL" => 10000025, _ => 99_000_000 + ticker.Length };
        return new DhanGlobalSession
        {
            SessionDate = Session, SecurityId = id, Ticker = ticker, Role = pick?.Role ?? DhanGlobalRoles.UsContext,
            NseSymbol = pick?.NseSymbol, NseSharesPerUnit = pick?.NseSharesPerUnit, PrevClose = prev, Close = close,
        };
    }

    private static readonly DhanNseClose Nifty = new(DhanGlobalCatalogue.Nifty50, Session, 26_012.35m, 26_090.60m);

    [Fact]
    public void An_india_fund_is_set_against_its_index_and_in_percent_only()
    {
        var move = DhanGlobalOvernight.Move(Row("INDY", 47.28m, 47.0570m), Nifty, usdInr: 84.20m)!;
        Assert.Equal((-0.47m, -0.30m), (move.ChangePercent, move.NseChangePercent));
        Assert.Null(move.ImpliedInr);       // a fund's price is not an index level
    }

    [Fact]
    public void An_adrs_close_is_turned_into_rupees_a_share_by_its_ratio()
    {
        // HDFC Bank: one ADS is three NSE shares. $36.50 x 84.20 / 3 = ₹1,024.43.
        var nse = new DhanNseClose("NSE:HDFCBANK-EQ", Session, 1_000.00m, 1_004.00m);
        var move = DhanGlobalOvernight.Move(Row("HDB", 35.86m, 36.50m), nse, usdInr: 84.20m)!;

        Assert.Equal((1.78m, -0.40m), (move.ChangePercent, move.NseChangePercent));
        Assert.Equal((1_024.43m, 2.44m, 84.20m), (move.ImpliedInr!.Value, move.ImpliedVsNsePercent!.Value, move.UsdInr!.Value));

        // Infosys, one share an ADS.
        var infy = DhanGlobalOvernight.Move(Row("INFY", 19.00m, 19.342m), new DhanNseClose("NSE:INFY-EQ", Session, 1_583.00m, 1_589.36m), 84.20m)!;
        Assert.Equal((1.80m, 1_628.60m), (infy.ChangePercent, infy.ImpliedInr!.Value));
    }

    [Fact]
    public void Without_a_rate_or_an_nse_close_the_adr_has_its_move_alone()
    {
        var noRate = DhanGlobalOvernight.Move(Row("IBN", 30.00m, 30.30m), new DhanNseClose("NSE:ICICIBANK-EQ", Session, 1_400m, 1_390m), null)!;
        Assert.Equal((1.00m, 0.72m), (noRate.ChangePercent, noRate.NseChangePercent!.Value));
        Assert.Null(noRate.ImpliedInr);
        var noNse = DhanGlobalOvernight.Move(Row("IBN", 30.00m, 30.30m), null, 84.20m)!;
        Assert.Null(noNse.ImpliedInr);
        Assert.Null(noNse.NseChangePercent);
    }

    [Fact]
    public void No_close_or_no_previous_close_is_no_move()
    {
        Assert.Null(DhanGlobalOvernight.Move(Row("SPY", null, 739m), null, null));
        Assert.Null(DhanGlobalOvernight.Move(Row("SPY", 738.86m, null), null, null));
    }

    [Fact]
    public void The_line_names_the_adrs_then_the_india_funds_then_spy_and_qqq()
    {
        var moves = new[]
        {
            DhanGlobalOvernight.Move(Row("QQQ", 666.26m, 672.252m), null, null)!,
            DhanGlobalOvernight.Move(Row("INDY", 47.28m, 47.0570m), Nifty, null)!,
            DhanGlobalOvernight.Move(Row("AAPL", 350.95m, 346.112m), null, null)!,            // recorded, not in the line
            DhanGlobalOvernight.Move(Row("SPY", 738.86m, 738.687m), null, null)!,
            DhanGlobalOvernight.Move(Row("INFY", 19.00m, 19.342m), new DhanNseClose("NSE:INFY-EQ", Session, 1_583.00m, 1_589.36m), 84.20m)!,
        };

        Assert.Equal(
            "US overnight (Dhan, Thu 3 Dec close): Infosys ADR +1.8% overnight vs NSE close -0.4% (₹1,628.60 a share at ₹84.20/$, +2.9% vs the NSE close); "
            + "India 50 ETF (INDY) -0.5% overnight vs NIFTY 50 at the NSE close -0.3%; S&P 500 (SPY) 0.0%, Nasdaq 100 (QQQ) +0.9%.",
            DhanGlobalOvernight.Text(Session, moves));
        // Ira's spoken briefing has about 350 characters for everything: the same in a few words.
        Assert.Equal("US overnight: INFY ADR +1.8% vs NSE -0.4%, INDY -0.5% vs NIFTY 50 -0.3%, SPY 0.0%, QQQ +0.9%.",
            DhanGlobalOvernight.Brief(moves));
    }

    [Fact]
    public void Nothing_to_say_is_no_line()
    {
        Assert.Null(DhanGlobalOvernight.Text(Session, []));
        Assert.Null(DhanGlobalOvernight.Text(Session, [DhanGlobalOvernight.Move(Row("AAPL", 350.95m, 346.112m), null, null)!]));
        Assert.Null(DhanGlobalOvernight.Brief([]));
    }

    [Theory]
    [InlineData(1.75, "+1.8%")]
    [InlineData(-0.44, "-0.4%")]
    [InlineData(0.04, "0.0%")]
    [InlineData(-0.04, "0.0%")]
    public void Percentages_read_to_one_decimal_with_their_sign(double percent, string text)
        => Assert.Equal(text, DhanGlobalOvernight.Signed((decimal)percent));

    [Fact]
    public void Iras_briefing_says_the_us_night_after_the_plan_and_before_the_news()
    {
        var plain = new IraMorning(new IraMacro("lean bullish", "0.80"), null, null, null);
        var both = plain with { UsOvernight = "US overnight (Dhan, Thu 3 Dec close): S&P 500 (SPY) +0.1%.", OvernightNews = new DhanOvernightNews(4, 1, 2, ["INFY"]) };

        Assert.Equal(IraAlertText.Morning(plain) + " US overnight (Dhan, Thu 3 Dec close): S&P 500 (SPY) +0.1%. Overnight news on F&O stocks and indices (Dhan): 4, 1 negative (INFY).",
            IraAlertText.Morning(both));
        Assert.DoesNotContain("US overnight", IraAlertText.Morning(plain));
    }

    // ---------- which night the morning reads ----------

    [Theory]
    [InlineData(2026, 12, 4, 3, 15, "2026-12-03")]    // Friday 08:45 IST: Thursday's US session
    [InlineData(2026, 12, 7, 3, 15, "2026-12-04")]    // Monday 08:45 IST: Friday's
    [InlineData(2026, 12, 3, 20, 23, "2026-12-02")]   // during Thursday's session: Wednesday's
    [InlineData(2026, 12, 28, 3, 15, "2026-12-24")]   // after Christmas: the early close of the 24th
    public void The_morning_reads_the_last_us_session_that_has_closed(int y, int m, int d, int h, int mi, string session)
        => Assert.Equal(DateOnly.Parse(session), DhanGlobalOvernightReader.LastClosedSession(Utc(y, m, d, h, mi))!.Date);

    [Fact]
    public async Task The_reader_says_the_night_until_the_next_nse_close_and_nothing_after()
    {
        await using var db = MarketIntelligenceTestKit.Db();
        db.DhanGlobalSessions.AddRange(Row("INDY", 47.28m, 47.0570m), Row("SPY", 738.86m, 738.687m));
        await db.SaveChangesAsync();
        var niftyBars = new[]
        {
            Minute1(Ist(2026, 12, 2, 15, 29), 26_090.60m),
            Minute1(Ist(2026, 12, 3, 15, 29), 26_012.35m),
        };
        var reader = new DhanGlobalOvernightReader(db, BarsOnly.Of(niftyBars), new NseDays(), NullLogger<DhanGlobalOvernightReader>.Instance);

        var morning = await reader.LatestAsync(Ist(2026, 12, 4, 8, 45));
        Assert.Equal("US overnight (Dhan, Thu 3 Dec close): India 50 ETF (INDY) -0.5% overnight vs NIFTY 50 at the NSE close -0.3%; S&P 500 (SPY) 0.0%.", morning!.Text);
        Assert.Equal("US overnight: INDY -0.5% vs NIFTY 50 -0.3%, SPY 0.0%.", morning.Brief);

        Assert.Null(await reader.LatestAsync(Ist(2026, 12, 4, 15, 31)));     // NSE has closed since: old news
    }

    [Fact]
    public async Task No_recorded_session_is_no_line()
    {
        await using var db = MarketIntelligenceTestKit.Db();
        var reader = new DhanGlobalOvernightReader(db, BarsOnly.Of([]), new NseDays(), NullLogger<DhanGlobalOvernightReader>.Instance);
        Assert.Null(await reader.LatestAsync(Ist(2026, 12, 4, 8, 45)));
    }

    private static LiveBarResponse Minute1(DateTime startUtc, decimal close) => new()
    {
        Symbol = DhanGlobalCatalogue.Nifty50, Resolution = "1m", BarStartUtc = startUtc, Open = close, High = close, Low = close, Close = close,
    };

    /// <summary>Weekdays trade on NSE, 09:15-15:30 IST.</summary>
    private sealed class NseDays : IMarketSessionService
    {
        public MarketSessionInfo GetSessionInfo(DateTime utcNow, string exchange, string segment)
        {
            var day = IstTime.DateOf(utcNow);
            return new MarketSessionInfo
            {
                Exchange = exchange,
                Segment = segment,
                UtcNow = utcNow,
                IsTradingDay = day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                SessionOpenUtc = IstTime.FromIst(day.ToDateTime(new TimeOnly(9, 15))),
                SessionCloseUtc = IstTime.FromIst(day.ToDateTime(new TimeOnly(15, 30))),
            };
        }

        public bool IsMarketOpen(DateTime utcNow, string exchange, string segment) => false;

        public DateTime GetNextMarketOpenUtc(DateTime utcNow, string exchange, string segment) => utcNow;
    }

    /// <summary>A live-data service that answers GetBarsUntilAsync from a list (newest first, as the real one does) and nothing else.</summary>
    public class BarsOnly : DispatchProxy
    {
        private IReadOnlyList<LiveBarResponse> _bars = [];

        public static ILiveDataService Of(IReadOnlyList<LiveBarResponse> bars)
        {
            var proxy = Create<ILiveDataService, BarsOnly>();
            ((BarsOnly)(object)proxy)._bars = bars;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(ILiveDataService.GetBarsUntilAsync)) throw new NotSupportedException(method?.Name);
            var until = (DateTime)args![3]!;
            IReadOnlyList<LiveBarResponse> answer = _bars.Where(b => b.BarStartUtc <= until).OrderByDescending(b => b.BarStartUtc).ToList();
            return Task.FromResult(answer);
        }
    }
}
