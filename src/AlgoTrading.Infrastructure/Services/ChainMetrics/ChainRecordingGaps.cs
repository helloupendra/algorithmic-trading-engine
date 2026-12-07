namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>
/// Where a day's recorded chain has holes: minutes with no capture, captures
/// that carried far fewer strikes than the rest of the day, and a recorder that
/// has stopped writing while the market is open.
/// </summary>
/// <remarks>
/// A chain that was not recorded cannot be rebuilt: from 25 Nov to 4 Dec 2026
/// NIFTY had one full day of captures. The page has to say which minutes it is
/// showing from a capture and which it is not, and never draw a missing minute
/// as if it were a quiet one. Pure, so the rules are pinned by tests.
/// </remarks>
public static class ChainRecordingGaps
{
    /// <summary>A missing stretch this short or shorter is a capture landing late in its minute, not a gap.</summary>
    public const int MinWindowMinutes = 2;

    /// <summary>A capture with fewer strikes than this share of the day's usual count is thin.</summary>
    public const double ThinShare = 0.8;

    public const string Missing = "missing";
    public const string Thin = "thin";
    public const string Stalled = "stalled";

    /// <summary>One stretch of the session, inclusive of both minutes.</summary>
    public readonly record struct Window(string Kind, DateTime FromUtc, DateTime ToUtc, int Minutes, int? Strikes);

    /// <summary>What a day's captures cover.</summary>
    /// <param name="ExpectedMinutes">Minutes of the session up to now (or its close).</param>
    /// <param name="RecordedMinutes">Of those, the minutes with a capture.</param>
    /// <param name="TypicalStrikes">The median strike count of the day's captures.</param>
    /// <param name="StalledSinceUtc">The last capture, when the recorder has written nothing for longer than it should while the session is open.</param>
    public sealed record Report(
        int ExpectedMinutes,
        int RecordedMinutes,
        int? TypicalStrikes,
        DateTime? LastCaptureUtc,
        DateTime? StalledSinceUtc,
        IReadOnlyList<Window> Windows)
    {
        public int MissingMinutes => ExpectedMinutes - RecordedMinutes;
    }

    /// <summary>
    /// The gaps in one session's captures of one expiry.
    /// </summary>
    /// <param name="openUtc">The session's first minute.</param>
    /// <param name="closeUtc">When the contract stops trading that day.</param>
    /// <param name="captures">Each capture's time and strike count, any order.</param>
    /// <param name="nowUtc">Minutes after now are not expected yet.</param>
    /// <param name="staleAfter">How long the recorder may go quiet in an open session before it is called stalled.</param>
    public static Report Analyse(
        DateTime openUtc,
        DateTime closeUtc,
        IReadOnlyCollection<(DateTime CapturedUtc, int Strikes)> captures,
        DateTime nowUtc,
        TimeSpan staleAfter)
    {
        var open = Minute(openUtc);
        var sorted = captures.OrderBy(c => c.CapturedUtc).ToList();
        var last = sorted.Count > 0 ? sorted[^1].CapturedUtc : (DateTime?)null;

        // The minutes the session has had so far. The minute in progress is
        // not owed yet, and nor is the one before it while its capture may
        // still be on its way.
        var end = closeUtc <= nowUtc ? Minute(closeUtc) : Minute(nowUtc - staleAfter);
        int expected = end > open ? (int)(end - open).TotalMinutes : 0;

        var recorded = new HashSet<DateTime>(sorted.Select(c => Minute(c.CapturedUtc)).Where(m => m >= open && m < end));
        var windows = new List<Window>();

        // Minutes without a capture, in runs.
        DateTime? runStart = null;
        for (var m = open; m < end; m = m.AddMinutes(1))
        {
            bool hole = !recorded.Contains(m);
            if (hole && runStart is null) runStart = m;
            if (!hole && runStart is { } start)
            {
                AddRun(windows, Missing, start, m.AddMinutes(-1), null);
                runStart = null;
            }
        }

        // A recorder that has gone quiet in an open session is named as such,
        // from its last capture, rather than as a stretch that ends now.
        DateTime? stalledSince = null;
        bool sessionOpen = nowUtc >= openUtc && nowUtc < closeUtc;
        if (sessionOpen && (last is null || nowUtc - last.Value > staleAfter))
        {
            stalledSince = last;
            var from = last is { } l ? Minute(l).AddMinutes(1) : open;
            if (runStart is { } start && start < from) AddRun(windows, Missing, start, from.AddMinutes(-1), null);
            windows.Add(new Window(Stalled, from, Minute(nowUtc), Math.Max(0, (int)(Minute(nowUtc) - from).TotalMinutes) + 1, null));
        }
        else if (runStart is { } start)
        {
            AddRun(windows, Missing, start, end.AddMinutes(-1), null);
        }

        // Captures far thinner than the day's usual, in runs of minutes.
        int? typical = null;
        var inSession = sorted.Where(c => c.CapturedUtc >= open && c.CapturedUtc < closeUtc).ToList();
        if (inSession.Count > 0)
        {
            var counts = inSession.Select(c => c.Strikes).Order().ToList();
            typical = counts[counts.Count / 2];
            int floor = (int)Math.Floor(typical.Value * ThinShare);
            Window? run = null;
            foreach (var c in inSession)
            {
                var m = Minute(c.CapturedUtc);
                if (c.Strikes < floor)
                {
                    run = run is { } r && (m - r.ToUtc).TotalMinutes <= 1
                        ? r with { ToUtc = m, Minutes = (int)(m - r.FromUtc).TotalMinutes + 1, Strikes = Math.Min(r.Strikes ?? int.MaxValue, c.Strikes) }
                        : Flush(windows, run, new Window(Thin, m, m, 1, c.Strikes));
                }
                else if (run is not null)
                {
                    windows.Add(run.Value);
                    run = null;
                }
            }
            if (run is not null) windows.Add(run.Value);
        }

        return new Report(expected, recorded.Count, typical, last, stalledSince,
            windows.OrderBy(w => w.FromUtc).ThenBy(w => w.Kind, StringComparer.Ordinal).ToList());
    }

    private static Window Flush(List<Window> windows, Window? previous, Window next)
    {
        if (previous is { } p) windows.Add(p);
        return next;
    }

    private static void AddRun(List<Window> windows, string kind, DateTime fromMinute, DateTime toMinute, int? strikes)
    {
        int minutes = (int)(toMinute - fromMinute).TotalMinutes + 1;
        if (minutes >= MinWindowMinutes) windows.Add(new Window(kind, fromMinute, toMinute, minutes, strikes));
    }

    private static DateTime Minute(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
}
