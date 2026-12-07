namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// The option-chain alert rules, pure so the tests pin them: each takes stored
/// rows and returns what it found. A finding names its event, and an event is
/// recorded once a day however often a scan finds it again.
/// </summary>
public static class ChainAlertRules
{
    /// <summary>One ATM IV reading.</summary>
    public readonly record struct IvPoint(DateTime MinuteUtc, double AtmIv);

    /// <summary>ATM IV moved by the threshold or more between two minutes.</summary>
    public sealed record IvJumpFound(bool Up, DateTime FromUtc, double From, DateTime ToUtc, double To)
    {
        public double Change => To - From;
    }

    /// <summary>One strike's one side built or unwound unusually fast.</summary>
    public sealed record OiSurgeFound(
        double Strike,
        bool IsCall,
        bool Build,
        long Before,
        long Now,
        long SideTotal,
        DateTime FromUtc,
        DateTime ToUtc)
    {
        public long Change => Now - Before;
        public double Percent => Before > 0 ? 100.0 * Change / Before : 0;
        public double SidePercent => SideTotal > 0 ? 100.0 * Math.Abs(Change) / SideTotal : 0;
    }

    /// <summary>
    /// The newest reading against the newest one at least
    /// <paramref name="minutes"/> before it, no more than three minutes past
    /// that, so a gap in the recording is not read as a jump. Null when it moved
    /// less than <paramref name="points"/>.
    /// </summary>
    public static IvJumpFound? IvJump(IReadOnlyList<IvPoint> sortedPoints, int minutes, double points)
    {
        if (sortedPoints.Count < 2 || points <= 0) return null;
        var now = sortedPoints[^1];
        var target = now.MinuteUtc.AddMinutes(-minutes);
        var oldest = target.AddMinutes(-3);
        for (int i = sortedPoints.Count - 2; i >= 0; i--)
        {
            var before = sortedPoints[i];
            if (before.MinuteUtc > target) continue;
            if (before.MinuteUtc < oldest) return null;
            double change = now.AtmIv - before.AtmIv;
            if (!double.IsFinite(change) || Math.Abs(change) < points) return null;
            return new IvJumpFound(change > 0, before.MinuteUtc, before.AtmIv, now.MinuteUtc, now.AtmIv);
        }

        return null;
    }

    /// <summary>
    /// Every strike within <paramref name="strikes"/> steps of the index whose
    /// OI on one side changed between the two rows by at least
    /// <paramref name="percent"/>% of its own earlier OI and
    /// <paramref name="sidePercent"/>% of that side's OI across those strikes.
    /// A strike with no OI before is left out: a new strike's first OI is not a
    /// surge.
    /// </summary>
    public static IReadOnlyList<OiSurgeFound> OiSurges(
        Domain.Entities.OptionChainMinute before,
        Domain.Entities.OptionChainMinute now,
        int strikes,
        double percent,
        double sidePercent)
    {
        var found = new List<OiSurgeFound>();
        if (now.Strikes.Length == 0 || before.Strikes.Length == 0) return found;

        double step = ChainMetricsReader.StrikeStep(now.Strikes);
        if (step <= 0) return found;
        double spot = (double)now.SpotPrice;
        // The money ±N strikes as the thresholds were measured: within N steps of the index.
        double reach = strikes * step + 1e-6;

        var earlier = new Dictionary<double, int>();
        for (int i = 0; i < before.Strikes.Length; i++) earlier[before.Strikes[i]] = i;

        var watched = new List<int>();
        for (int i = 0; i < now.Strikes.Length; i++)
            if (Math.Abs(now.Strikes[i] - spot) <= reach) watched.Add(i);
        if (watched.Count == 0) return found;

        foreach (bool isCall in new[] { true, false })
        {
            var nowOi = isCall ? now.CallOi : now.PutOi;
            var beforeOi = isCall ? before.CallOi : before.PutOi;
            long total = watched.Sum(i => At(nowOi, i) ?? 0);
            if (total <= 0) continue;

            foreach (int i in watched)
            {
                if (At(nowOi, i) is not { } current) continue;
                if (!earlier.TryGetValue(now.Strikes[i], out int j) || At(beforeOi, j) is not { } previous || previous <= 0) continue;
                long change = current - previous;
                if (change == 0) continue;
                if (100.0 * Math.Abs(change) / previous < percent) continue;
                if (100.0 * Math.Abs(change) / total < sidePercent) continue;
                found.Add(new OiSurgeFound(now.Strikes[i], isCall, change > 0, previous, current, total, before.MinuteUtc, now.MinuteUtc));
            }
        }

        return found;
    }

    /// <summary>"chain:{underlying}:{IST day}:{event}", the alert's once-a-day identity.</summary>
    public static string DedupeKey(string underlying, DateOnly day, string what) =>
        $"chain:{underlying}:{day:yyyy-MM-dd}:{what}";

    /// <summary>The event part of an OI surge's key: strike, side and direction.</summary>
    public static string OiEvent(OiSurgeFound surge) =>
        $"oi:{surge.Strike.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}{(surge.IsCall ? "CE" : "PE")}:{(surge.Build ? "build" : "unwind")}";

    private static long? At(long?[] values, int i) => i < values.Length ? values[i] : null;
}
