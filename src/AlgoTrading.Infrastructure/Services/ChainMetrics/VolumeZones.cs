using AlgoTrading.Contracts.OptionChain;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The pure part of the volume zones: which closed minutes belong to a window at
/// one moment, the volume at each price row over them, and the busy areas (zones)
/// and thin ones (gaps) around the price.
/// </summary>
/// <remarks>
/// <para>
/// Nothing later than the moment asked for is ever read: a minute counts once it
/// has closed. So the zones for 11:00 are the same at 11:00 and a week on, which a
/// backtest of them needs.
/// </para>
/// <para>For looking at. No script's entry or exit reads this; whether the zones hold has not been tested.</para>
/// </remarks>
public static class VolumeZones
{
    public const string Fixed = "fixed";
    public const string Session = "session";

    public const int DefaultCandles = 360;
    public const int MinCandles = 30;
    public const int MaxCandles = 1000;
    public static readonly IReadOnlyList<int> Timeframes = [1, 5, 15];

    /// <param name="Rows">Price rows between the window's low and high.</param>
    /// <param name="MinStrength">A zone's fullest row holds at least this share of the POC row's volume.</param>
    /// <param name="PerSide">At most this many zones above the price, and as many below; the fullest are kept.</param>
    /// <param name="RowsApart">Two zones' fullest rows are at least this many rows apart.</param>
    /// <param name="PeakReach">A zone's fullest row holds no less than any row this near: a hill of its own, not another's slope.</param>
    /// <param name="EdgeShare">A zone reaches out from its fullest row while the next row holds this share of it...</param>
    /// <param name="EdgeRows">...and at most this many rows each way.</param>
    /// <param name="ThinShare">A gap's rows each hold less than this share of the POC row's volume; a gap is two rows or more.</param>
    /// <param name="Gaps">At most this many gaps, the nearest.</param>
    public sealed record Rules(
        int Rows = 110, double MinStrength = 0.45, int PerSide = 5, int RowsApart = 10, int PeakReach = 3,
        double EdgeShare = 0.75, int EdgeRows = 3, double ThinShare = 0.25, int Gaps = 5);

    /// <summary>
    /// The minutes a window holds at <paramref name="asOfUtc"/>, oldest first: of
    /// <paramref name="day"/> alone, or of the last <paramref name="candles"/>
    /// candles (counted in each session from 09:15) whatever day they fell on.
    /// </summary>
    public static (List<VolumeProfileMath.FutureRow> Minutes, int Candles) Window(
        IEnumerable<VolumeProfileMath.FutureRow> rows, string mode, DateOnly day, int timeframe, int candles,
        Func<DateOnly, int> minutesOn, DateTime asOfUtc)
    {
        var closed = rows
            .Where(r => r.BarStartUtc.AddMinutes(1) <= asOfUtc)
            .Select(r => (Row: r, Day: IstTime.DateOf(DateTime.SpecifyKind(r.BarStartUtc, DateTimeKind.Utc)), Minute: VolumeProfileMath.MinuteOfSession(r.BarStartUtc)))
            .Where(x => x.Day <= day && x.Minute >= 0 && x.Minute < minutesOn(x.Day))
            .Where(x => mode != Session || x.Day == day)
            .OrderBy(x => x.Row.BarStartUtc)
            .GroupBy(x => (x.Day, Slot: x.Minute / timeframe))
            .ToList();
        var kept = mode == Session ? closed : closed.TakeLast(candles).ToList();
        return (kept.SelectMany(g => g.Select(x => x.Row)).ToList(), kept.Count);
    }

    public sealed record Zone(string Label, double Low, double High, double Peak, double Strength, double Distance);
    public sealed record Gap(double Low, double High, double Distance);
    public sealed record Result(double RowSize, double Poc, double Low, double High, IReadOnlyList<Zone> Zones, IReadOnlyList<Gap> Gaps);

    /// <summary>The zones and gaps of a window around <paramref name="price"/>; null when nothing traded in it, or all at one price.</summary>
    public static Result? Build(IReadOnlyList<VolumeProfileMath.FutureRow> minutes, decimal price, Rules? rules = null)
    {
        var r = rules ?? new Rules();
        var traded = minutes.Where(m => m.Volume > 0).ToList();
        if (traded.Count == 0) return null;
        double low = (double)traded.Min(m => m.Low), high = (double)traded.Max(m => m.High), at = (double)price;
        if (high <= low) return null;
        double size = (high - low) / r.Rows;

        // A minute's volume is spread evenly over the rows its high-low touches, as on the page's own profile.
        var volume = new double[r.Rows];
        int RowOf(double p) => Math.Clamp((int)((p - low) / size), 0, r.Rows - 1);
        foreach (var m in traded)
        {
            int a = RowOf((double)m.Low), b = RowOf((double)m.High);
            double share = (double)m.Volume / (b - a + 1);
            for (int k = a; k <= b; k++) volume[k] += share;
        }

        double Middle(int k) => low + (k + 0.5) * size;
        double Away(double from, double to) => at < from ? from - at : at > to ? at - to : 0;
        double most = volume.Max();
        int poc = Array.IndexOf(volume, most);

        // The fullest hills first, so that where two are too close the fuller one stays.
        var kept = new List<(int Row, bool Above, double Low, double High)>();
        int above = 0, below = 0;
        foreach (int k in Enumerable.Range(0, r.Rows)
                     .Where(k => volume[k] >= r.MinStrength * most && IsHill(k))
                     .OrderByDescending(k => volume[k]).ThenBy(k => Math.Abs(Middle(k) - at)))
        {
            bool up = Middle(k) >= at;
            if ((up ? above : below) >= r.PerSide || kept.Any(z => Math.Abs(z.Row - k) < r.RowsApart)) continue;
            int a = k, b = k;
            while (a > 0 && k - a < r.EdgeRows && volume[a - 1] >= r.EdgeShare * volume[k]) a--;
            while (b < r.Rows - 1 && b - k < r.EdgeRows && volume[b + 1] >= r.EdgeShare * volume[k]) b++;
            kept.Add((k, up, low + a * size, low + (b + 1) * size));
            if (up) above++; else below++;
        }

        // Numbered outward from the price, and listed from the highest price down.
        Zone Named((int Row, bool Above, double Low, double High) z, int i) =>
            new($"{(z.Above ? 'R' : 'S')}{i + 1}", z.Low, z.High, Middle(z.Row), volume[z.Row] / most, Away(z.Low, z.High));
        var zones = kept.Where(z => z.Above).OrderBy(z => z.Row).Select(Named).Reverse()
            .Concat(kept.Where(z => !z.Above).OrderByDescending(z => z.Row).Select(Named))
            .ToList();

        // Runs of thin rows. The lowest and highest row are left out: price only touched them.
        var gaps = new List<Gap>();
        for (int k = 0; k < r.Rows; k++)
        {
            if (volume[k] >= r.ThinShare * most) continue;
            int end = k;
            while (end + 1 < r.Rows && volume[end + 1] < r.ThinShare * most) end++;
            int from = Math.Max(k, 1), to = Math.Min(end, r.Rows - 2);
            if (to > from) gaps.Add(new Gap(low + from * size, low + (to + 1) * size, Away(low + from * size, low + (to + 1) * size)));
            k = end;
        }
        var near = gaps.OrderBy(g => g.Distance).Take(r.Gaps).OrderByDescending(g => g.Low).ToList();
        return new Result(size, Middle(poc), low, high, zones, near);

        bool IsHill(int k)
        {
            for (int n = Math.Max(0, k - r.PeakReach); n <= Math.Min(r.Rows - 1, k + r.PeakReach); n++)
                if (volume[n] > volume[k]) return false;
            return true;
        }
    }
}
