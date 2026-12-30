using AlgoTrading.Contracts.OptionChain;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The pure part of the volume profile page: which future is read, and its
/// one-minute rows and the index's become sessions, with each day's premium
/// over the index.
/// </summary>
/// <remarks>
/// One contract for every session shown. Until 30 Dec 2026 each day was read
/// from the contract that traded most that day, and around a monthly expiry
/// that changed from day to day (24 Dec January, 28 Dec December, 29 Dec
/// January): the "previous day" levels then came from a contract some 150
/// points away, and a day's high was not the one the footprint showed.
/// </remarks>
public static class VolumeProfileMath
{
    /// <summary>Minutes of the cash session, 09:15–15:29 IST; the derivatives trade on to 15:45 since 7 Dec 2026.</summary>
    public const int CashMinutes = 375;

    public const int DefaultSessions = 6;
    public const int MaxSessions = 10;

    /// <summary>One one-minute bar of a future.</summary>
    public sealed record FutureRow(string Symbol, DateTime BarStartUtc, decimal Open, decimal High, decimal Low, decimal Close, long Volume);

    /// <summary>One one-minute close of the index.</summary>
    public sealed record IndexRow(DateTime BarStartUtc, decimal Close);

    /// <summary>Minutes from 09:15 IST of that bar's own day.</summary>
    public static int MinuteOfSession(DateTime barStartUtc)
    {
        var ist = IstTime.ToIst(DateTime.SpecifyKind(barStartUtc, DateTimeKind.Utc));
        return ist.Hour * 60 + ist.Minute - (9 * 60 + 15);
    }

    /// <summary>One listed future.</summary>
    public sealed record Contract(string Symbol, DateOnly Expiry);

    /// <summary>
    /// The future to read up to <paramref name="day"/>: the nearest that has not
    /// expired, as the footprint's recorder takes it (DhanDepth200Schedule), so
    /// that both pages show one day high. Only the underlying's own symbols: the
    /// master has carried NIFTYNXT50 futures under NIFTY.
    /// </summary>
    public static Contract? ContractOn(IEnumerable<Contract> listed, string underlying, DateOnly day)
    {
        string prefix = $"NSE:{underlying}";
        return listed
            .Where(c => c.Expiry >= day && c.Symbol.StartsWith(prefix, StringComparison.Ordinal)
                && c.Symbol.Length > prefix.Length + 1 && char.IsDigit(c.Symbol[prefix.Length]) && char.IsDigit(c.Symbol[prefix.Length + 1]))
            .OrderBy(c => c.Expiry).ThenBy(c => c.Symbol, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// The last <paramref name="count"/> sessions of one future up to
    /// <paramref name="through"/>: its bars in minute order from the 09:15 open
    /// (the pre-open auction is not a bar), and the median of (future close −
    /// index close) over the minutes both have. A day is complete unless it is
    /// <paramref name="today"/> and <paramref name="nowUtc"/> is before its close.
    /// </summary>
    /// <param name="minutesOn">How many minutes the future traded that day (375, or 390 to 15:45).</param>
    public static List<VolumeProfileSessionResponse> Sessions(
        IEnumerable<FutureRow> futures, IEnumerable<IndexRow> index, DateOnly through, int count,
        Func<DateOnly, int> minutesOn, DateOnly today, DateTime nowUtc)
    {
        var byDay = futures
            .Select(r => (Row: r, Day: IstTime.DateOf(DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc)), Minute: MinuteOfSession(r.BarStartUtc)))
            .Where(x => x.Day <= through && x.Minute >= 0 && x.Minute < minutesOn(x.Day))
            .GroupBy(x => x.Day)
            .OrderByDescending(g => g.Key)
            .Take(Math.Clamp(count, 1, MaxSessions))
            .OrderBy(g => g.Key)
            .ToList();

        var indexByDay = index
            .Select(r => (Day: IstTime.DateOf(DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc)), Minute: MinuteOfSession(r.BarStartUtc), r.Close))
            .Where(x => x.Minute is >= 0 and < CashMinutes)
            .GroupBy(x => x.Day)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.Minute).ToDictionary(m => m.Key, m => m.Last().Close));

        var sessionEndToday = IstTime.FromIst(today.ToDateTime(new TimeOnly(9, 15))).AddMinutes(minutesOn(today));
        var sessions = new List<VolumeProfileSessionResponse>();
        foreach (var day in byDay)
        {
            var bars = day
                .GroupBy(x => x.Minute)
                .Select(g => g.OrderBy(x => x.Row.BarStartUtc).Last())
                .OrderBy(x => x.Minute)
                .ToList();

            var session = new VolumeProfileSessionResponse
            {
                Date = day.Key,
                FutureSymbol = bars[^1].Row.Symbol,
                SessionMinutes = minutesOn(day.Key),
                DayHigh = bars.Max(x => x.Row.High),
                DayLow = bars.Min(x => x.Row.Low),
                Complete = day.Key < today || (day.Key == today && nowUtc >= sessionEndToday),
                LastBarUtc = DateTime.SpecifyKind(bars[^1].Row.BarStartUtc, DateTimeKind.Utc),
            };
            foreach (var b in bars)
            {
                session.Minutes.Add(b.Minute);
                session.Open.Add(b.Row.Open);
                session.High.Add(b.Row.High);
                session.Low.Add(b.Row.Low);
                session.Close.Add(b.Row.Close);
                session.Volume.Add(Math.Max(0, b.Row.Volume));
            }
            if (indexByDay.TryGetValue(day.Key, out var closes))
                session.Basis = Median(bars.Where(b => closes.ContainsKey(b.Minute)).Select(b => b.Row.Close - closes[b.Minute]).ToList());
            sessions.Add(session);
        }
        return sessions;
    }

    /// <summary>The middle value (the mean of the two middle ones for an even count), rounded to the paisa; null when empty.</summary>
    public static decimal? Median(List<decimal> values)
    {
        if (values.Count == 0) return null;
        values.Sort();
        int n = values.Count;
        decimal m = n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2;
        return Math.Round(m, 2);
    }
}
