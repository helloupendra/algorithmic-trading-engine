using AlgoTrading.Contracts.OptionChain;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The arithmetic behind the flow chart: what the option chain and the
/// near-month future did under each candle of the index, and a four-point score
/// of the side each reading favours. No database here, so every number can be
/// checked against a hand-worked session.
/// </summary>
/// <remarks>
/// Minutes are counted from the session's open (minute 0 is 09:15 IST). The
/// definitions follow the 11 Dec 2026 sample the owner approved; the score is a
/// sample reading, not a tested rule.
/// <list type="bullet">
/// <item>volume: the future's candle volume is at least 0.5 standard deviations above the mean of the 20 candles before it; a point to the side the candle moved.</item>
/// <item>fresh: the chain's open interest near the money rose over the candle and the volume was not below normal (z ≥ 0); a point to the side the candle moved.</item>
/// <item>oiDelta: since the open, put OI added times |delta| less call OI added times delta; above zero a call point, below a put point.</item>
/// <item>volDelta: in the candle, call volume times delta less put volume times |delta|; above zero a call point, below a put point.</item>
/// </list>
/// </remarks>
public static class OptionFlowMath
{
    /// <summary>Strikes either side of the money the delta-weighted sums read.</summary>
    public const int StrikeWindow = 10;

    /// <summary>Candles of history behind a volume z-score.</summary>
    public const int ZLookback = 20;

    public const double StrongVolumeZ = 0.5;

    /// <summary>Minutes in the cash session, 09:15 to 15:29 IST.</summary>
    public const int IndexSessionMinutes = 375;

    /// <summary>Minutes the chain is read for, 09:15 to 15:44 IST (the derivatives close).</summary>
    public const int ChainSessionMinutes = 390;

    public static readonly int[] Timeframes = [1, 5, 15];

    /// <summary>One leg of one capture: its OI and the session's cumulative volume as reported, and its delta (negative for a put).</summary>
    public readonly record struct Leg(decimal Strike, bool Call, long? OpenInterest, long? Volume, double? Delta);

    /// <summary>One capture of the chain, on its session minute.</summary>
    public sealed record Capture(int Minute, DateTime CapturedUtc, decimal Spot, IReadOnlyList<Leg> Legs);

    /// <summary>One index bar of one minute.</summary>
    public readonly record struct Bar(int Minute, decimal Open, decimal High, decimal Low, decimal Close);

    /// <summary>What one capture says.</summary>
    public sealed record Minute(
        int Index,
        DateTime CapturedUtc,
        decimal Spot,
        double OiDelta,
        double VolumeDelta,
        decimal? CallWall,
        long? CallWallOi,
        decimal? PutWall,
        long? PutWallOi,
        double? Pcr,
        IReadOnlyDictionary<(decimal Strike, bool Call), long> WindowOi);

    /// <summary>The usual gap between strikes (50 for NIFTY); 50 when it cannot be told.</summary>
    public static decimal StrikeStep(IEnumerable<decimal> strikes)
    {
        var sorted = strikes.Distinct().Order().ToList();
        var gaps = new Dictionary<decimal, int>();
        for (int i = 1; i < sorted.Count; i++)
        {
            decimal gap = sorted[i] - sorted[i - 1];
            if (gap > 0) gaps[gap] = gaps.GetValueOrDefault(gap) + 1;
        }
        return gaps.Count == 0 ? 50m : gaps.OrderByDescending(g => g.Value).ThenBy(g => g.Key).First().Key;
    }

    /// <summary>The strike nearest the spot on the grid (half rounds to even, as the sample read it).</summary>
    public static decimal AtTheMoney(decimal spot, decimal step) => Math.Round(spot / step) * step;

    /// <summary>
    /// Each capture read in time order. Open interest is measured from each leg's
    /// first reading of the session; a minute's volume is the cumulative volume
    /// less the leg's previous reading (the whole of it at the session's first
    /// capture). A leg with no delta counts for neither sum.
    /// </summary>
    public static List<Minute> Minutes(IReadOnlyList<Capture> captures, decimal step)
    {
        var result = new List<Minute>(captures.Count);
        var baseOi = new Dictionary<(decimal, bool), long>();
        var lastVolume = new Dictionary<(decimal, bool), long>();
        bool first = true;

        foreach (var capture in captures.OrderBy(c => c.CapturedUtc))
        {
            foreach (var leg in capture.Legs)
                if (leg.OpenInterest is long oi) baseOi.TryAdd((leg.Strike, leg.Call), oi);

            decimal atm = AtTheMoney(capture.Spot, step);
            decimal reach = StrikeWindow * step;
            double oiDelta = 0, volumeDelta = 0;
            var windowOi = new Dictionary<(decimal Strike, bool Call), long>();

            foreach (var leg in capture.Legs)
            {
                var key = (leg.Strike, leg.Call);
                long? traded = null;
                if (leg.Volume is long cumulative)
                {
                    if (lastVolume.TryGetValue(key, out long before)) traded = Math.Max(0, cumulative - before);
                    else if (first) traded = cumulative;
                    lastVolume[key] = cumulative;
                }

                if (Math.Abs(leg.Strike - atm) > reach) continue;
                if (leg.OpenInterest is long oiNow) windowOi[key] = oiNow;
                if (leg.Delta is not double delta || double.IsNaN(delta)) continue;

                double size = Math.Abs(delta);
                if (leg.OpenInterest is long oi)
                {
                    double added = oi - baseOi[key];
                    oiDelta += leg.Call ? -added * size : added * size;
                }
                if (traded is long v)
                    volumeDelta += leg.Call ? v * size : -v * size;
            }

            var interests = capture.Legs
                .GroupBy(l => l.Strike)
                .Select(g => new OptionChainAnalytics.StrikeInterest(
                    g.Key,
                    g.Where(l => l.Call).Sum(l => l.OpenInterest ?? 0),
                    g.Where(l => !l.Call).Sum(l => l.OpenInterest ?? 0)))
                .ToList();
            decimal? callWall = OptionChainAnalytics.HeaviestStrike(interests, "CE", capture.Spot);
            decimal? putWall = OptionChainAnalytics.HeaviestStrike(interests, "PE", capture.Spot);
            long calls = interests.Sum(s => s.CallOpenInterest), puts = interests.Sum(s => s.PutOpenInterest);

            result.Add(new Minute(
                capture.Minute, capture.CapturedUtc, capture.Spot, oiDelta, volumeDelta,
                callWall, callWall is { } c ? interests.First(s => s.Strike == c).CallOpenInterest : null,
                putWall, putWall is { } p ? interests.First(s => s.Strike == p).PutOpenInterest : null,
                calls > 0 ? (double)puts / calls : null,
                windowOi));
            first = false;
        }

        return result;
    }

    /// <summary>
    /// A candle's volume from one-minute volumes: the sum when at least 80% of
    /// the minutes it covers so far were recorded, else null.
    /// </summary>
    public static long? CandleVolume(IReadOnlyDictionary<int, long> volumes, int from, int to)
    {
        if (to < from) return null;
        int present = 0;
        long sum = 0;
        for (int m = from; m <= to; m++)
            if (volumes.TryGetValue(m, out long v)) { present++; sum += v; }
        int needed = (int)Math.Ceiling(0.8 * (to - from + 1));
        return present > 0 && present >= needed ? sum : null;
    }

    /// <summary>
    /// How many standard deviations (population) the current volume sits from the
    /// mean of the last <see cref="ZLookback"/> before it; null with fewer, with
    /// a history of zeros, or with no spread at all.
    /// </summary>
    public static double? VolumeZ(IReadOnlyList<long> history, long current)
    {
        if (history.Count < ZLookback) return null;
        var last = history.Skip(history.Count - ZLookback).ToList();
        if (last.All(v => v == 0)) return null;
        double mean = last.Average();
        double sd = Math.Sqrt(last.Sum(v => (v - mean) * (v - mean)) / last.Count);
        return sd > 0 ? (current - mean) / sd : null;
    }

    /// <summary>The volumes of a session's candles on the index grid, for the z-scores of the next session's first candles.</summary>
    public static List<long> SessionCandleVolumes(IReadOnlyDictionary<int, long> volumes, int timeframe)
    {
        var list = new List<long>();
        for (int a = 0; a < IndexSessionMinutes; a += timeframe)
            if (CandleVolume(volumes, a, Math.Min(a + timeframe, IndexSessionMinutes) - 1) is long v) list.Add(v);
        return list;
    }

    /// <summary>
    /// The session's candles of <paramref name="timeframe"/> minutes, each with the
    /// chain read at its last capture and the score.
    /// </summary>
    /// <param name="index">The index's one-minute bars.</param>
    /// <param name="futureVolume">The future's volume by minute.</param>
    /// <param name="previousCandleVolumes">The previous session's candle volumes on the same grid, oldest first.</param>
    /// <param name="minutes">The chain, capture by capture (<see cref="Minutes"/>).</param>
    /// <param name="sessionStartUtc">09:15 IST of the session.</param>
    /// <param name="throughMinute">The last minute that has finished; a candle past it is still forming.</param>
    public static List<OptionFlowCandleResponse> Candles(
        IReadOnlyList<Bar> index,
        IReadOnlyDictionary<int, long> futureVolume,
        IReadOnlyList<long> previousCandleVolumes,
        IReadOnlyList<Minute> minutes,
        int timeframe,
        DateTime sessionStartUtc,
        int throughMinute)
    {
        var bars = index.Where(b => b.Minute is >= 0 and < IndexSessionMinutes).ToDictionary(b => b.Minute);
        var chain = minutes.ToDictionary(m => m.Index);
        var candles = new List<OptionFlowCandleResponse>();
        var history = new List<long>(previousCandleVolumes);

        for (int a = 0; a < IndexSessionMinutes; a += timeframe)
        {
            int b = Math.Min(a + timeframe, IndexSessionMinutes) - 1;
            var inside = Enumerable.Range(a, b - a + 1).Where(bars.ContainsKey).Select(m => bars[m]).ToList();
            if (inside.Count == 0) continue;

            bool complete = b <= throughMinute;
            var candle = new OptionFlowCandleResponse
            {
                StartUtc = sessionStartUtc.AddMinutes(a),
                Complete = complete,
                Open = inside[0].Open,
                High = inside.Max(x => x.High),
                Low = inside.Min(x => x.Low),
                Close = inside[^1].Close,
            };

            candle.FutureVolume = CandleVolume(futureVolume, a, Math.Min(b, Math.Max(a, throughMinute)));
            if (candle.FutureVolume is long volume)
            {
                candle.VolumeZ = VolumeZ(history, volume);
                if (complete) history.Add(volume);
            }

            var end = LastCapture(chain, a, b);
            if (end is not null)
            {
                candle.ChainAtUtc = DateTime.SpecifyKind(end.CapturedUtc, DateTimeKind.Utc);
                candle.Spot = end.Spot;
                candle.OiDelta = Math.Round(end.OiDelta, 2);
                candle.CallWall = end.CallWall;
                candle.CallWallOi = end.CallWallOi;
                candle.PutWall = end.PutWall;
                candle.PutWallOi = end.PutWallOi;
                candle.Pcr = end.Pcr is { } pcr ? Math.Round(pcr, 3) : null;
                candle.VolumeDelta = Math.Round(Enumerable.Range(a, b - a + 1).Where(chain.ContainsKey).Sum(m => chain[m].VolumeDelta), 2);

                var before = a == 0 ? null : LastCapture(chain, a - timeframe, a - 1);
                if (before is not null)
                {
                    double change = 0;
                    foreach (var (key, oi) in end.WindowOi)
                        if (before.WindowOi.TryGetValue(key, out long then)) change += oi - then;
                    candle.OiChange = change;
                }
            }

            Score(candle);
            candles.Add(candle);
        }

        return candles;
    }

    /// <summary>Fills a candle's call and put points from its readings.</summary>
    public static void Score(OptionFlowCandleResponse candle)
    {
        candle.Call.Clear();
        candle.Put.Clear();
        int moved = Math.Sign(candle.Close - candle.Open);
        void To(int sign, string point) => (sign > 0 ? candle.Call : candle.Put).Add(point);

        if (moved != 0 && candle.VolumeZ is >= StrongVolumeZ) To(moved, "volume");
        if (moved != 0 && candle.OiChange is > 0 && candle.VolumeZ is >= 0) To(moved, "fresh");
        if (candle.OiDelta is { } w && w != 0) To(Math.Sign(w), "oiDelta");
        if (candle.VolumeDelta is { } vd && vd != 0) To(Math.Sign(vd), "volDelta");
    }

    private static Minute? LastCapture(IReadOnlyDictionary<int, Minute> chain, int from, int to)
    {
        for (int m = to; m >= Math.Max(0, from); m--)
            if (chain.TryGetValue(m, out var found)) return found;
        return null;
    }
}
