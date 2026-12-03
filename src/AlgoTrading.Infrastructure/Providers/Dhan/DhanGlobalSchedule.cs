using System.Globalization;
using AlgoTrading.Infrastructure.Services;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

/// <summary>One US trading day's regular session, in UTC.</summary>
/// <param name="Date">The New York date of the session.</param>
/// <param name="EarlyClose">True on a 13:00 close (the day after Thanksgiving, Christmas Eve, 3 July).</param>
public sealed record UsEquitySession(DateOnly Date, DateTime OpenUtc, DateTime CloseUtc, bool EarlyClose);

/// <summary>
/// The regular session of the US stock market, which the NYSE and Nasdaq keep
/// alike: 09:30–16:00 New York time on weekdays, 13:00 on the three early-close
/// days, and closed on the ten NYSE holidays. Computed from the rules, not read
/// from a list, so it never runs out of years.
/// </summary>
/// <remarks>
/// <para>
/// The holidays and early closes are NYSE Rule 7.2 as published for 2025–2027:
/// New Year's Day, Martin Luther King Jr. Day, Washington's Birthday, Good Friday,
/// Memorial Day, Juneteenth (from 2022), Independence Day, Labor Day, Thanksgiving
/// and Christmas. A holiday on a Sunday is kept on the Monday and one on a Saturday
/// on the Friday, except New Year's Day: when 1 January is a Saturday the market
/// opens on the Friday before, the last day of the accounting year. The early
/// closes are 3 July (when it is Monday to Thursday), the day after Thanksgiving,
/// and 24 December (Monday to Thursday).
/// </para>
/// <para>
/// What rules cannot know: a closure the exchange announces at short notice (a
/// national day of mourning, as on 9 Jan 2025). On such a night the recorder
/// connects, Dhan sends no trade, and the night ends as "nothing streamed".
/// </para>
/// <para>
/// New York's clock comes from the operating system's time-zone database, as
/// MCX's evening close does (<see cref="MarketSessionService"/>), so a change of
/// the daylight-saving rule arrives with the database. Without the database the
/// rule in force since 2007 is used (second Sunday of March to first Sunday of
/// November, 02:00 local).
/// </para>
/// </remarks>
public static class UsEquityCalendar
{
    public static readonly TimeOnly Open = new(9, 30);
    public static readonly TimeOnly Close = new(16, 0);
    public static readonly TimeOnly EarlyCloseTime = new(13, 0);

    /// <summary>New York's time zone, with its daylight saving.</summary>
    public static readonly TimeZoneInfo NewYork = ResolveNewYork();

    /// <summary>The session on a New York date, or null on a weekend or a holiday.</summary>
    public static UsEquitySession? SessionOn(DateOnly date)
    {
        if (HolidayOn(date) is not null) return null;
        bool early = IsEarlyClose(date);
        return new UsEquitySession(
            date,
            ToUtc(date, Open),
            ToUtc(date, early ? EarlyCloseTime : Close),
            early);
    }

    /// <summary>The most recent session that opened at or before <paramref name="nowUtc"/>; null only if none in the last two weeks.</summary>
    public static UsEquitySession? LatestOpenedBy(DateTime nowUtc)
    {
        var day = NewYorkDate(nowUtc);
        for (int back = 0; back < 14; back++)
        {
            var session = SessionOn(day.AddDays(-back));
            if (session is not null && session.OpenUtc <= nowUtc) return session;
        }

        return null;
    }

    /// <summary>The New York calendar date at a UTC instant.</summary>
    public static DateOnly NewYorkDate(DateTime utc)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), NewYork));

    /// <summary>A New York wall-clock time on a date, as UTC (daylight saving included).</summary>
    public static DateTime ToUtc(DateOnly date, TimeOnly time)
        => TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), NewYork);

    /// <summary>The holiday's name on a date the market is closed for one, "Saturday"/"Sunday" on a weekend; null on a trading day.</summary>
    public static string? HolidayOn(DateOnly date)
    {
        if (date.DayOfWeek == DayOfWeek.Saturday) return "Saturday";
        if (date.DayOfWeek == DayOfWeek.Sunday) return "Sunday";

        int y = date.Year;
        // New Year's Day: a Sunday's is kept on Monday 2 January; a Saturday's is not kept at all.
        var newYear = new DateOnly(y, 1, 1);
        if (date == newYear || (newYear.DayOfWeek == DayOfWeek.Sunday && date == newYear.AddDays(1))) return "New Year's Day";

        if (date == NthWeekday(y, 1, DayOfWeek.Monday, 3)) return "Martin Luther King Jr. Day";
        if (date == NthWeekday(y, 2, DayOfWeek.Monday, 3)) return "Washington's Birthday";
        if (date == EasterSunday(y).AddDays(-2)) return "Good Friday";
        if (date == LastWeekday(y, 5, DayOfWeek.Monday)) return "Memorial Day";
        if (y >= 2022 && date == Observed(new DateOnly(y, 6, 19))) return "Juneteenth";
        if (date == Observed(new DateOnly(y, 7, 4))) return "Independence Day";
        if (date == NthWeekday(y, 9, DayOfWeek.Monday, 1)) return "Labor Day";
        if (date == Thanksgiving(y)) return "Thanksgiving";
        if (date == Observed(new DateOnly(y, 12, 25))) return "Christmas";
        return null;
    }

    /// <summary>True on a 13:00 close: 3 July and 24 December when they fall Monday to Thursday, and the day after Thanksgiving.</summary>
    public static bool IsEarlyClose(DateOnly date)
    {
        if (HolidayOn(date) is not null) return false;
        if (date == Thanksgiving(date.Year).AddDays(1)) return true;
        bool mondayToThursday = date.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Thursday;
        return mondayToThursday && ((date.Month == 7 && date.Day == 3) || (date.Month == 12 && date.Day == 24));
    }

    private static DateOnly Thanksgiving(int year) => NthWeekday(year, 11, DayOfWeek.Thursday, 4);

    /// <summary>A Saturday holiday is kept on the Friday before, a Sunday one on the Monday after.</summary>
    private static DateOnly Observed(DateOnly holiday) => holiday.DayOfWeek switch
    {
        DayOfWeek.Saturday => holiday.AddDays(-1),
        DayOfWeek.Sunday => holiday.AddDays(1),
        _ => holiday,
    };

    private static DateOnly NthWeekday(int year, int month, DayOfWeek day, int n)
    {
        var first = new DateOnly(year, month, 1);
        int shift = ((int)day - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(shift + 7 * (n - 1));
    }

    private static DateOnly LastWeekday(int year, int month, DayOfWeek day)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        int back = ((int)last.DayOfWeek - (int)day + 7) % 7;
        return last.AddDays(-back);
    }

    /// <summary>Easter Sunday in the Gregorian calendar (the anonymous algorithm, Meeus/Jones/Butcher).</summary>
    public static DateOnly EasterSunday(int year)
    {
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = (19 * a + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31, day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateOnly(year, month, day);
    }

    private static TimeZoneInfo ResolveNewYork()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // try the other name
            }
        }

        // The US rule since 2007: 02:00 on the second Sunday of March to 02:00 on the first Sunday of November.
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("US Eastern (rule since 2007)", TimeSpan.FromHours(-5),
            "US Eastern", "EST", "EDT", [rule]);
    }
}

/// <summary>One night's recording window: the US session it follows, and when the socket opens and must be closed.</summary>
public sealed record DhanGlobalWindow(UsEquitySession Session, DateTime ConnectUtc, DateTime DisconnectUtc);

/// <summary>What the recorder did for one US session, as far as this API process knows.</summary>
/// <param name="Starts">Processes started for the session.</param>
/// <param name="Stopped">True once a run ended in a way another start would only repeat: it reached the end, or Dhan refused it.</param>
public sealed record DhanGlobalNight(DateOnly Session, int Starts, DateTime? LastStartUtc, bool Running, bool Stopped)
{
    public static DhanGlobalNight None(DateOnly session) => new(session, 0, null, false, false);
}

/// <summary>
/// When the US stocks are recorded: each US session from five minutes before its
/// open to ten after its close, which is the Indian night. Pure, so the window,
/// daylight saving, the holidays and the guard against the Indian session are
/// pinned by tests.
/// </summary>
/// <remarks>
/// <para>
/// In IST that is 19:55–02:40 while New York keeps standard time (November to
/// March) and 18:55–01:40 in its summer time; 19:55–23:40 on a winter early close.
/// Nothing here is written in IST: the window is New York's session, converted.
/// </para>
/// <para>
/// The client id has five Dhan sockets, shared by every feed, and a sixth knocks
/// the oldest off with 805, which in the day is the live NSE feed. So this socket
/// is never open in the Indian day: a window that would touch
/// <see cref="IndianDayFrom"/>–<see cref="IndianDayUntil"/> IST on any date (the
/// pre-open to after the 200-level depth recorder's 15:47 end) is refused whole.
/// US hours never come near it; the guard is there so that no change of hours,
/// zone data or setting can make it happen.
/// </para>
/// </remarks>
public static class DhanGlobalSchedule
{
    /// <summary>The socket opens this long before the US open, so it is subscribed before the first trade.</summary>
    public static readonly TimeSpan ConnectBeforeOpen = TimeSpan.FromMinutes(5);

    /// <summary>And is closed this long after the close, for the closing print and Dhan's last OHLC packet.</summary>
    public static readonly TimeSpan DisconnectAfterClose = TimeSpan.FromMinutes(10);

    /// <summary>The Indian day no global socket may touch, IST: from the NSE pre-open's run-up to past every day recorder.</summary>
    public static readonly TimeOnly IndianDayFrom = new(8, 30);

    public static readonly TimeOnly IndianDayUntil = new(16, 30);

    /// <summary>A start later than this before the window's end is not worth a socket.</summary>
    public static readonly TimeSpan LastStartBeforeEnd = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Processes allowed in a night: the first, and five more after one that failed,
    /// 1, 2, 4, 8 and 16 minutes apart. With at most ten connects in each, at least
    /// 5 s apart, a night can make no more than sixty: a reconnect loop is how the
    /// client id got blocked on 16 Sep 2026.
    /// </summary>
    public const int MaxStartsPerNight = 6;

    public static readonly TimeSpan FirstRetryAfter = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(16);

    /// <summary>The window around a session, or null when it would touch the Indian day.</summary>
    public static DhanGlobalWindow? WindowFor(UsEquitySession? session)
    {
        if (session is null) return null;
        var window = new DhanGlobalWindow(session, session.OpenUtc - ConnectBeforeOpen, session.CloseUtc + DisconnectAfterClose);
        return TouchesIndianDay(window.ConnectUtc, window.DisconnectUtc) ? null : window;
    }

    /// <summary>
    /// The window that is on, or the next one if it opens within the day: the first of
    /// yesterday's, today's and tomorrow's New York sessions (by New York date) that has
    /// not ended. At 08:45 IST New York is still on the evening before, so tonight's
    /// window is tomorrow's there. Null when none of the three has one (a weekend, a holiday).
    /// </summary>
    public static DhanGlobalWindow? WindowAt(DateTime nowUtc)
    {
        var today = UsEquityCalendar.NewYorkDate(nowUtc);
        foreach (var date in new[] { today.AddDays(-1), today, today.AddDays(1) })
        {
            var window = WindowFor(UsEquityCalendar.SessionOn(date));
            if (window is not null && nowUtc < window.DisconnectUtc) return window;
        }

        return null;
    }

    /// <summary>
    /// True when any moment from <paramref name="fromUtc"/> to <paramref name="untilUtc"/>
    /// falls between <see cref="IndianDayFrom"/> and <see cref="IndianDayUntil"/> IST on
    /// any date. Every IST day the stretch touches is checked, so a window longer than a
    /// day, or one that crosses IST midnight, cannot slip past.
    /// </summary>
    public static bool TouchesIndianDay(DateTime fromUtc, DateTime untilUtc)
    {
        if (untilUtc < fromUtc) (fromUtc, untilUtc) = (untilUtc, fromUtc);
        for (var day = IstTime.DateOf(fromUtc); day <= IstTime.DateOf(untilUtc); day = day.AddDays(1))
        {
            var bandFrom = IstTime.FromIst(day.ToDateTime(IndianDayFrom));
            var bandUntil = IstTime.FromIst(day.ToDateTime(IndianDayUntil));
            if (fromUtc < bandUntil && untilUtc > bandFrom) return true;
        }

        return false;
    }

    /// <summary>The least time between a night's start number <paramref name="starts"/> and the next.</summary>
    public static TimeSpan RetryAfter(int starts)
    {
        if (starts <= 0) return TimeSpan.Zero;
        var pause = FirstRetryAfter * Math.Pow(2, Math.Min(starts - 1, 10));
        return pause < MaxRetryAfter ? pause : MaxRetryAfter;
    }

    /// <summary>Whether to start the recorder now: inside the window, nothing running, starts left, the pause over.</summary>
    public static bool Due(DateTime nowUtc, DhanGlobalWindow? window, DhanGlobalNight night)
    {
        if (window is null || night.Session != window.Session.Date) return false;
        if (night.Running || night.Stopped || night.Starts >= MaxStartsPerNight) return false;
        if (night.LastStartUtc is { } last && nowUtc - last < RetryAfter(night.Starts)) return false;
        if (TouchesIndianDay(nowUtc, window.DisconnectUtc)) return false;
        return nowUtc >= window.ConnectUtc && nowUtc < window.DisconnectUtc - LastStartBeforeEnd;
    }

    /// <summary>
    /// What a process's exit code means. The contract with
    /// <c>market_data/live/dhan_global.py</c>: change both together.
    /// </summary>
    public static DhanGlobalExit ReadExit(int? exitCode) => exitCode switch
    {
        0 => DhanGlobalExit.Recorded,
        3 => DhanGlobalExit.NothingStreamed,
        4 => DhanGlobalExit.Refused,
        5 => DhanGlobalExit.Busy,
        6 => DhanGlobalExit.NotAllowed,
        _ => DhanGlobalExit.Failed,
    };
}

/// <summary>How one recorder process ended.</summary>
public enum DhanGlobalExit
{
    /// <summary>Exit 0: it stayed to the end of the window and stored bars.</summary>
    Recorded,

    /// <summary>Exit 3: it stayed to the end and Dhan sent no trade in the session (an unscheduled US closure, or a dead feed).</summary>
    NothingStreamed,

    /// <summary>Exit 4: Dhan refused it (805 too many sockets, 806 no data plan, a token refused with no other to try). Nothing more tonight.</summary>
    Refused,

    /// <summary>Exit 5: another global recorder held the lock (one left running by an API that died). Tried again later, like a failure.</summary>
    Busy,

    /// <summary>Exit 6: the recorder's own clock put the window inside the Indian day, and it opened nothing. Nothing more tonight.</summary>
    NotAllowed,

    /// <summary>Anything else: it may be started again while the window and the night's starts allow.</summary>
    Failed,
}

/// <summary>
/// The recorder's nights, shared by the scheduler that starts it and the status
/// endpoint that reports it. A singleton; an API restart starts the night afresh,
/// which allows <see cref="DhanGlobalSchedule.MaxStartsPerNight"/> more starts.
/// </summary>
public sealed class DhanGlobalState
{
    private readonly object _gate = new();
    private DhanGlobalNight? _night;
    private DateOnly? _saidFor;
    private readonly HashSet<string> _said = [];

    /// <summary>The last process's outcome, in a line; null before the first.</summary>
    public string? LastOutcome { get; private set; }

    public DateTime? LastEndedUtc { get; private set; }

    public DhanGlobalNight Night(DateOnly session)
    {
        lock (_gate)
        {
            return _night is { } night && night.Session == session ? night : DhanGlobalNight.None(session);
        }
    }

    public void Started(DateOnly session, DateTime atUtc)
    {
        lock (_gate)
        {
            var night = Night(session);
            _night = night with { Starts = night.Starts + 1, LastStartUtc = atUtc, Running = true };
        }
    }

    public void Ended(DateOnly session, DateTime atUtc, DhanGlobalExit exit, string outcome)
    {
        lock (_gate)
        {
            var night = Night(session);
            bool final = exit is DhanGlobalExit.Recorded or DhanGlobalExit.NothingStreamed or DhanGlobalExit.Refused or DhanGlobalExit.NotAllowed;
            _night = night with { Running = false, Stopped = night.Stopped || final };
            LastOutcome = outcome;
            LastEndedUtc = atUtc;
        }
    }

    /// <summary>True the first time <paramref name="what"/> is asked about for a session: for the one System message a night.</summary>
    public bool FirstTime(DateOnly session, string what)
    {
        lock (_gate)
        {
            if (_saidFor != session)
            {
                _saidFor = session;
                _said.Clear();
            }

            return _said.Add(what);
        }
    }
}

/// <summary>The recorder's command line: the contract with <c>market_data/live/dhan_global.py</c>.</summary>
public static class DhanGlobalCommand
{
    public const string Module = "market_data.live.dhan_global";

    public static IReadOnlyList<string> Arguments(DhanGlobalWindow window) =>
    [
        "-m", Module,
        "--session", window.Session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "--open", Utc(window.Session.OpenUtc),
        "--close", Utc(window.Session.CloseUtc),
        "--until", Utc(window.DisconnectUtc),
    ];

    private static string Utc(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
