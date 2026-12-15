using AlgoTrading.Contracts.OptionChain;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The pure part of the volume profile page: one-minute rows of the near
/// futures and of the index become sessions, each of the future that traded
/// most that day, with the day's premium over the index.
/// </summary>
public static class VolumeProfileMath
{
    /// <summary>Minutes of the cash session, 09:15–15:29 IST.</summary>
    public const int SessionMinutes = 375;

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

    /// <summary>
    /// The last <paramref name="count"/> sessions up to <paramref name="through"/>:
    /// per IST day, the contract with the most volume in the cash session; its
    /// bars in minute order; the median of (future close − index close) over the
    /// minutes both have. A day is complete unless it is <paramref name="today"/>
    /// and <paramref name="nowUtc"/> is before 15:30 IST.
    /// </summary>
    public static List<VolumeProfileSessionResponse> Sessions(
        IEnumerable<FutureRow> futures, IEnumerable<IndexRow> index, DateOnly through, int count, DateOnly today, DateTime nowUtc)
    {
        var byDay = futures
            .Select(r => (Row: r, Day: IstTime.DateOf(DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc)), Minute: MinuteOfSession(r.BarStartUtc)))
            .Where(x => x.Day <= through && x.Minute is >= 0 and < SessionMinutes)
            .GroupBy(x => x.Day)
            .OrderByDescending(g => g.Key)
            .Take(Math.Clamp(count, 1, MaxSessions))
            .OrderBy(g => g.Key)
            .ToList();

        var indexByDay = index
            .Select(r => (Day: IstTime.DateOf(DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc)), Minute: MinuteOfSession(r.BarStartUtc), r.Close))
            .Where(x => x.Minute is >= 0 and < SessionMinutes)
            .GroupBy(x => x.Day)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.Minute).ToDictionary(m => m.Key, m => m.Last().Close));

        var sessionEndToday = IstTime.FromIst(today.ToDateTime(new TimeOnly(9, 15))).AddMinutes(SessionMinutes);
        var sessions = new List<VolumeProfileSessionResponse>();
        foreach (var day in byDay)
        {
            // The active contract: most volume that day; on a tie, the nearer one (the first by symbol order given).
            var symbol = day
                .GroupBy(x => x.Row.Symbol)
                .Select(g => (Symbol: g.Key, Volume: g.Sum(x => x.Row.Volume)))
                .OrderByDescending(x => x.Volume)
                .First().Symbol;
            var bars = day
                .Where(x => x.Row.Symbol == symbol)
                .GroupBy(x => x.Minute)
                .Select(g => g.OrderBy(x => x.Row.BarStartUtc).Last())
                .OrderBy(x => x.Minute)
                .ToList();

            var session = new VolumeProfileSessionResponse
            {
                Date = day.Key,
                FutureSymbol = symbol,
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
