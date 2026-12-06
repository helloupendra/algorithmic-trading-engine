using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Infrastructure.Providers.Dhan;

// Every evening, the day's index option minutes go into option_history_bars, so the
// Strategy Lab's history ends at the last session instead of the last manual import.
// Before this, the table ended on whatever day someone last posted an import: on
// 6 Dec 2026 it ended on 16 Sep. The work is the console's import (one queue, one
// job at a time), asked for by a clock: each underlying's last CatchUpDays trading
// days, where every day already stored costs no request, so an evening missed is
// filled on the next one.

/// <summary>When the evening's import runs, and what it asks for. Pure, so the schedule is pinned by tests.</summary>
public static class DhanOptionHistoryDaily
{
    public static readonly IReadOnlyList<string> OptionTypes = new[] { "CE", "PE" };

    /// <summary>
    /// The trading days to import now, oldest and newest, or null when none is due:
    /// nothing from 45 minutes before a session opens until <paramref name="afterClose"/>
    /// after it closes, and nothing once the newest closed day has been imported.
    /// </summary>
    /// <param name="importedThrough">The newest day an earlier evening imported whole.</param>
    public static (DateOnly From, DateOnly To)? Due(
        DateTime nowUtc,
        Func<DateOnly, DhanSessionDay> session,
        TimeSpan afterClose,
        int catchUpDays,
        DateOnly? importedThrough)
    {
        var plan = DhanStockBarSchedule.Plan(nowUtc, session, afterClose, catchUpDays, new HashSet<DateOnly>());
        if (plan.Days.Count == 0) return null;

        var newest = plan.Days[0];
        if (importedThrough is { } through && through >= newest) return null;
        return (plan.Days[^1], newest);
    }

    /// <summary>One import per underlying: 1-minute bars of the nearest weekly expiry, calls and puts.</summary>
    /// <remarks>
    /// The same series the backfill of 6 Dec 2026 stored (WEEK, code 1, 1m), which
    /// the Lab reads. BANKNIFTY has no weeklies; Dhan answers its WEEK with the
    /// monthly series.
    /// </remarks>
    public static IReadOnlyList<DhanOptionHistoryRequest> Requests(
        IEnumerable<string> underlyings, int strikesEachSide, DateOnly from, DateOnly to)
    {
        int each = Math.Clamp(strikesEachSide, 0, DhanRollingOptions.MaxStrikeOffset);
        var offsets = Enumerable.Range(-each, 2 * each + 1).ToList();
        return underlyings
            .Select(u => u.Trim().ToUpperInvariant())
            .Distinct()
            .Select(u => new DhanOptionHistoryRequest(u, from, to, offsets, OptionTypes, "WEEK", 1, "1"))
            .ToList();
    }

    /// <summary>The names Dhan serves expired options for, and the ones it does not.</summary>
    public static (IReadOnlyList<string> Known, IReadOnlyList<string> Unknown) Sort(IEnumerable<string> underlyings)
    {
        var known = new List<string>();
        var unknown = new List<string>();
        foreach (var name in underlyings.Select(u => u.Trim().ToUpperInvariant()).Distinct())
        {
            try
            {
                _ = DhanRollingOptions.OptionUnderlying(name);
                known.Add(name);
            }
            catch (NotSupportedException)
            {
                unknown.Add(name);
            }
        }
        return (known, unknown);
    }

    /// <summary>True when every import completed with no window failed: the days are stored and need no retry.</summary>
    public static bool Whole(IEnumerable<(string Status, int WindowsFailed)> jobs) =>
        jobs.All(j => j.Status == "completed" && j.WindowsFailed == 0);
}

/// <summary>
/// Queues the evening's imports on <see cref="DhanOptionHistoryJobs"/> and watches
/// them; off unless <see cref="DhanOptionHistoryDailySettings.Enabled"/>.
/// </summary>
/// <remarks>
/// What it has imported is kept in memory only. After a restart it asks again for
/// the last <see cref="DhanOptionHistoryDailySettings.CatchUpDays"/> days, which
/// costs Dhan only the calendar read (one request per job), since every stored day
/// is skipped.
/// </remarks>
public sealed class DhanOptionHistoryDailyWorker : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>After an evening whose imports did not all complete, the next try waits this long.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    private readonly DhanOptionHistoryJobs _jobs;
    private readonly IMarketSessionService _sessions;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly ILogger<DhanOptionHistoryDailyWorker> _logger;

    private readonly List<DhanOptionHistoryJob> _queued = new();
    private DateOnly _queuedTo;
    private DateOnly? _importedThrough;
    private DateTime _retryAfterUtc = DateTime.MinValue;
    private string? _warnedUnknown;

    public DhanOptionHistoryDailyWorker(
        DhanOptionHistoryJobs jobs,
        IMarketSessionService sessions,
        IOptionsMonitor<DhanSettings> settings,
        ILogger<DhanOptionHistoryDailyWorker> logger)
    {
        _jobs = jobs;
        _sessions = sessions;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(CheckEvery, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                // A check that could not run is tried again at the next one; it never stops the loop.
                _logger.LogWarning(ex, "Dhan option history, daily: the check could not run.");
            }

            try { await Task.Delay(CheckEvery, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void Tick(DateTime nowUtc)
    {
        var settings = _settings.CurrentValue.OptionHistoryDaily;
        if (!settings.Enabled) return;

        if (_queued.Count > 0)
        {
            if (_queued.Any(j => !j.IsFinished)) return;
            Settle(nowUtc);
            return;
        }
        if (nowUtc < _retryAfterUtc) return;

        var due = DhanOptionHistoryDaily.Due(
            nowUtc, Session, TimeSpan.FromMinutes(Math.Max(0, settings.AfterCloseMinutes)), settings.CatchUpDays, _importedThrough);
        if (due is not { } days) return;

        var (known, unknown) = DhanOptionHistoryDaily.Sort(settings.UnderlyingList);
        string unknownText = string.Join(", ", unknown);
        if (unknown.Count > 0 && _warnedUnknown != unknownText)
        {
            _warnedUnknown = unknownText;
            _logger.LogWarning("Dhan option history, daily: no expired options for {Unknown}; left out.", unknownText);
        }
        if (known.Count == 0) return;

        foreach (var request in DhanOptionHistoryDaily.Requests(known, settings.StrikesEachSide, days.From, days.To))
            _queued.Add(_jobs.Enqueue(request));
        _queuedTo = days.To;
        _logger.LogInformation(
            "Dhan option history, daily: queued {From:dd MMM}..{To:dd MMM} for {Underlyings}; days already stored are skipped.",
            days.From, days.To, string.Join(", ", known));
    }

    private void Settle(DateTime nowUtc)
    {
        long rows = _queued.Sum(j => j.RowsInserted);
        if (DhanOptionHistoryDaily.Whole(_queued.Select(j => (j.Status, j.WindowsFailed))))
        {
            _importedThrough = _queuedTo;
            _logger.LogInformation("Dhan option history, daily: stored through {To:dd MMM}, {Rows:N0} new rows.", _queuedTo, rows);
        }
        else
        {
            _retryAfterUtc = nowUtc + RetryAfter;
            _logger.LogWarning(
                "Dhan option history, daily: not whole through {To:dd MMM} ({Outcomes}); {Rows:N0} new rows; tried again in {Minutes:0} min.",
                _queuedTo,
                string.Join("; ", _queued.Select(j => $"{j.Request.Underlying} {j.Status}, {j.WindowsFailed} window(s) failed{(j.Message is null ? "" : ": " + j.Message)}")),
                rows,
                RetryAfter.TotalMinutes);
        }
        _queued.Clear();
    }

    private DhanSessionDay Session(DateOnly day)
    {
        var info = _sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        return new DhanSessionDay(info.IsTradingDay, info.SessionOpenUtc, info.SessionCloseUtc);
    }
}
