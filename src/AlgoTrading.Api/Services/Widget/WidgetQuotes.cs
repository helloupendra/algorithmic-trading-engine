using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AlgoTrading.Domain.ValueObjects;

namespace AlgoTrading.Api.Services.Widget;

/// <summary>Where the market stands, as a price widget draws it.</summary>
public enum WidgetState
{
    Open,
    Preopen,
    Evening,
    Weekend,
    Holiday,
}

/// <summary>
/// The rules behind the price widgets, kept free of the database and the clock so
/// each one can be checked on its own. <see cref="WidgetQuotesService"/> feeds them.
/// </summary>
public static class WidgetQuotes
{
    /// <summary>NSE's pre-open call auction starts at 09:00 IST.</summary>
    public static readonly TimeOnly PreopenStart = new(9, 0);

    /// <summary>The last regular-session minute; candles stamped later are the feed's after-close fill.</summary>
    public static readonly TimeOnly LastSessionMinute = new(15, 29);

    public static readonly TimeOnly SessionStart = new(9, 15);

    /// <summary>The end of the regular session: after it, a trading day's prices are that day's close.</summary>
    public static readonly TimeOnly SessionEnd = new(15, 30);

    /// <summary>
    /// The session a widget's prices belong to. While the market is open, and after the close on a
    /// trading day, that is today, even before the night's archive has written today's candles (until
    /// then the feed's last price is the close). Otherwise it is the last day with a close, or today
    /// when none is known.
    /// </summary>
    public static DateOnly SessionDate(WidgetState state, MarketSessionInfo session, IEnumerable<DateOnly> closeDates)
    {
        var today = DateOnly.FromDateTime(session.LocalNow);
        if (state == WidgetState.Open) return today;
        if (state == WidgetState.Evening && session.IsTradingDay && TimeOnly.FromDateTime(session.LocalNow) >= SessionEnd)
            return today;
        return closeDates.Where(d => d <= today).Select(d => (DateOnly?)d).LastOrDefault() ?? today;
    }

    public static WidgetState StateOf(MarketSessionInfo session, TimeOnly sessionOpenIst)
    {
        if (session.IsMarketOpen) return WidgetState.Open;
        if (!session.IsTradingDay)
            return session.IsHoliday ? WidgetState.Holiday : WidgetState.Weekend;
        var now = TimeOnly.FromDateTime(session.LocalNow);
        return now >= PreopenStart && now < sessionOpenIst ? WidgetState.Preopen : WidgetState.Evening;
    }

    public static string Name(WidgetState state) => state switch
    {
        WidgetState.Open => "open",
        WidgetState.Preopen => "preopen",
        WidgetState.Evening => "evening",
        WidgetState.Weekend => "weekend",
        _ => "holiday",
    };

    /// <summary>
    /// What a widget shows instead of the word "closed": the session the prices
    /// belong to ("Fri close", or "Close" on its own day), or the holiday's name.
    /// Null while the market is open.
    /// </summary>
    public static string? Chip(WidgetState state, DateOnly sessionDate, DateOnly today, string? holidayName) => state switch
    {
        WidgetState.Open => null,
        WidgetState.Preopen => "Pre-open",
        WidgetState.Holiday => holidayName ?? "Holiday",
        _ => sessionDate == today
            ? "Close"
            : sessionDate.ToString("ddd", CultureInfo.InvariantCulture) + " close",
    };

    // The circulars' names run long ("Prakash Gurpurb Sri Guru Nanak Dev"); a chip
    // has room for the name people use. Matched by a word in the official name.
    private static readonly (string Contains, string Short)[] HolidayShortNames =
    [
        ("Guru Nanak", "Guru Nanak Jayanti"),
        // Most specific first: "Diwali-Balipratipada" must not read as plain Diwali.
        ("Balipratipada", "Diwali Balipratipada"),
        ("Laxmi Pujan", "Diwali"),
        ("Diwali", "Diwali"),
        ("Republic", "Republic Day"),
        ("Independence", "Independence Day"),
        ("Gandhi", "Gandhi Jayanti"),
        ("Christmas", "Christmas"),
        ("Good Friday", "Good Friday"),
        ("Shivratri", "Mahashivratri"),
        ("Shivaratri", "Mahashivratri"),
        ("Holi", "Holi"),
        ("Id-Ul-Fitr", "Eid"),
        ("Ramzan", "Eid"),
        ("Bakri", "Bakri Id"),
        ("Muharram", "Muharram"),
        ("Dussehra", "Dussehra"),
        ("Dasara", "Dussehra"),
        ("Ganesh", "Ganesh Chaturthi"),
        ("Mahavir", "Mahavir Jayanti"),
        ("Ambedkar", "Ambedkar Jayanti"),
        ("Ram Navami", "Ram Navami"),
        ("Maharashtra", "Maharashtra Day"),
    ];

    public static string? ShortHolidayName(string? official)
    {
        if (string.IsNullOrWhiteSpace(official)) return null;
        foreach (var (contains, shortName) in HolidayShortNames)
        {
            if (official.Contains(contains, StringComparison.OrdinalIgnoreCase)) return shortName;
        }
        return official.Trim();
    }

    /// <summary>
    /// The last close before the week of <paramref name="sessionDate"/> — the base a
    /// weekly change is measured from. <paramref name="closes"/> is in date order.
    /// </summary>
    public static (DateOnly Date, decimal Close)? WeekBase(IReadOnlyList<(DateOnly Date, decimal Close)> closes, DateOnly sessionDate)
    {
        var monday = sessionDate.AddDays(-(((int)sessionDate.DayOfWeek + 6) % 7));
        for (var i = closes.Count - 1; i >= 0; i--)
        {
            if (closes[i].Date < monday) return closes[i];
        }
        return null;
    }

    /// <summary>The close that settles a day's change: the last close before <paramref name="date"/>.</summary>
    public static decimal? CloseBefore(IReadOnlyList<(DateOnly Date, decimal Close)> closes, DateOnly date)
    {
        for (var i = closes.Count - 1; i >= 0; i--)
        {
            if (closes[i].Date < date) return closes[i].Close;
        }
        return null;
    }

    /// <summary>
    /// Each IST date's close from one-minute candles: the last candle inside the
    /// session. The feed keeps writing flat candles after 15:30, which are not closes.
    /// </summary>
    public static List<(DateOnly Date, decimal Close)> DailyCloses(IEnumerable<(DateTime Ist, decimal Close)> minutes)
        => minutes
            .Where(m => InSession(m.Ist))
            .GroupBy(m => DateOnly.FromDateTime(m.Ist))
            .Select(g => (g.Key, g.MaxBy(m => m.Ist).Close))
            .OrderBy(d => d.Key)
            .ToList();

    /// <summary>One close every five minutes from 09:15, oldest first: the last minute of each five.</summary>
    public static List<decimal> FiveMinuteCloses(IEnumerable<(DateTime Ist, decimal Close)> minutes)
        => minutes
            .Where(m => InSession(m.Ist))
            .GroupBy(m => (int)(TimeOnly.FromDateTime(m.Ist) - SessionStart).TotalMinutes / 5)
            .OrderBy(g => g.Key)
            .Select(g => g.MaxBy(m => m.Ist).Close)
            .ToList();

    private static bool InSession(DateTime ist)
    {
        var t = TimeOnly.FromDateTime(ist);
        return t >= SessionStart && t <= LastSessionMinute;
    }

    public static decimal? Percent(decimal? change, decimal? from)
        => change is { } c && from is > 0 ? Math.Round(c / from.Value * 100m, 2) : null;

    /// <summary>
    /// Whether <paramref name="presented"/> is one of the configured widget keys.
    /// Every key is compared, by hash and in fixed time, so neither the answer's
    /// timing nor an early exit says how close a guess came.
    /// </summary>
    public static bool KeyMatches(string? presented, IEnumerable<string> keys)
    {
        if (string.IsNullOrWhiteSpace(presented) || presented.Length < MinKeyLength) return false;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(presented.Trim()));
        var match = false;
        foreach (var key in keys)
        {
            if (key.Length < MinKeyLength) continue;
            match |= CryptographicOperations.FixedTimeEquals(given, SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        }
        return match;
    }

    public const int MinKeyLength = 24;

    /// <summary>The keys in WIDGET_KEYS: comma-separated, one per device.</summary>
    public static IReadOnlyList<string> ParseKeys(string? configured)
        => (configured ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(k => k.Length >= MinKeyLength)
            .ToList();
}
