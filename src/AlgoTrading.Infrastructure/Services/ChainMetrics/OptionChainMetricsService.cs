using System.Diagnostics;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Patterns;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services.OptionHistory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>What the chain-minutes writer has done, for its status endpoint.</summary>
public sealed class OptionChainMetricsState
{
    private readonly object _gate = new();

    public bool Enabled { get; set; }
    public DateTime? LastPassUtc { get; private set; }
    public DateTime? NewestCaptureUtc { get; private set; }
    public long LiveRowsWritten { get; private set; }
    public long BackfillRowsWritten { get; private set; }
    public long HistoryRowsWritten { get; private set; }
    public int BackfillDaysQueued { get; private set; }
    public int BackfillDaysDone { get; private set; }
    public string? BackfillCurrent { get; private set; }
    public DateTime? BackfillFinishedUtc { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? LastErrorUtc { get; private set; }

    public void Live(DateTime nowUtc, int written, DateTime? newest)
    {
        lock (_gate)
        {
            LastPassUtc = nowUtc;
            LiveRowsWritten += written;
            if (newest is not null) NewestCaptureUtc = newest;
        }
    }

    public void Backfill(int queued, int done, string? current, int written, int fromHistory, DateTime? finishedUtc)
    {
        lock (_gate)
        {
            BackfillDaysQueued = queued;
            BackfillDaysDone = done;
            BackfillCurrent = current;
            BackfillRowsWritten += written;
            HistoryRowsWritten += fromHistory;
            BackfillFinishedUtc = finishedUtc;
        }
    }

    public void Failed(DateTime nowUtc, string message)
    {
        lock (_gate)
        {
            LastError = message;
            LastErrorUtc = nowUtc;
        }
    }
}

/// <summary>
/// Keeps <c>option_chain_minutes</c> filled: every capture as it lands, and,
/// a little at a time, every recorded day before it.
/// </summary>
/// <remarks>
/// <para>
/// Every <see cref="Interval"/> it prices the captures written since the last
/// pass (a few hundred rows of the snapshot table a minute). Then it spends what
/// is left of the pass on the backfill: the recorded days, newest first, a batch
/// of <see cref="OptionChainMinuteWriter.BatchCaptures"/> captures at a time with
/// a pause after each. While NSE's derivatives are open (and from half an hour
/// before) the backfill takes one batch a pass and only for today, so a restart
/// mid-session fills the morning without loading the server; outside those hours
/// it takes up to <see cref="OffHoursBudget"/> of each pass. A minute already
/// written is skipped, so it resumes after a restart where it stopped.
/// </para>
/// <para>
/// After a day's recorded captures, the minutes the recorder never captured are
/// filled from Dhan's 1-minute option history where it holds the day
/// (<c>OptionChainMetrics:HistoryUnderlyings</c>, NIFTY, BANKNIFTY and SENSEX),
/// from the first day the chain was recorded on: a row marked as such, with the
/// strikes around the money only.
/// </para>
/// <para>
/// Off with <c>OptionChainMetrics:Enabled=false</c>, for a second API on a
/// database another already fills (a second writer would only find its rows taken).
/// </para>
/// </remarks>
public sealed class OptionChainMetricsService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    /// <summary>Of each pass, the time the backfill may take outside market hours.</summary>
    public static readonly TimeSpan OffHoursBudget = TimeSpan.FromSeconds(12);

    /// <summary>The pause after each backfill batch, so the database serves others between them.</summary>
    public static readonly TimeSpan BatchPause = TimeSpan.FromMilliseconds(250);

    /// <summary>How far back the first live pass after a start looks; the backfill covers the rest.</summary>
    private static readonly TimeSpan FirstLookBack = TimeSpan.FromMinutes(10);

    /// <summary>How far behind the newest capture each live pass starts again, for a capture that committed late.</summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(3);

    /// <summary>The backfill's list of days is drawn again this often, to pick up the day just ended.</summary>
    private static readonly TimeSpan PlanFor = TimeSpan.FromHours(6);

    private static readonly string[] DefaultHistoryUnderlyings = ["NIFTY", "BANKNIFTY", "SENSEX"];

    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketSessionService _sessions;
    private readonly OptionChainMetricsState _state;
    private readonly IConfiguration _configuration;
    private readonly ILogger<OptionChainMetricsService> _logger;
    private readonly TimeProvider _time;

    private DateTime? _throughUtc;
    private Queue<(string Underlying, DateOnly Day)>? _plan;
    private DateTime _plannedUtc;
    private int _planned;
    private int _done;
    private (string Underlying, DateOnly Day, Queue<OptionChainMinuteWriter.CaptureKey> Missing)? _current;

    public OptionChainMetricsService(
        IServiceScopeFactory scopes,
        IMarketSessionService sessions,
        OptionChainMetricsState state,
        IConfiguration configuration,
        ILogger<OptionChainMetricsService> logger,
        TimeProvider? time = null)
    {
        _scopes = scopes;
        _sessions = sessions;
        _state = state;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool enabled = AlertSwitch.Read(_configuration, true, out var problem, "OptionChainMetrics:Enabled");
        if (problem is not null) _logger.LogWarning("Chain minutes: {Problem}", problem);
        _state.Enabled = enabled;
        if (!enabled)
        {
            _logger.LogInformation("Chain minutes are off (OptionChainMetrics:Enabled=false).");
            return;
        }

        // Let the API finish starting before the first read.
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await PassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var now = _time.GetUtcNow().UtcDateTime;
                _state.Failed(now, ex.Message);
                _logger.LogWarning(ex, "Chain minutes: pass failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PassAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var now = _time.GetUtcNow().UtcDateTime;

        // The live edge first: the newest captures are what the page and the alerts read.
        using (var scope = _scopes.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<OptionChainMinuteWriter>();
            var since = _throughUtc is { } through ? through - Overlap : now - FirstLookBack;
            var (liveWritten, newest) = await writer.CatchUpAsync(since, cancellationToken);
            if (newest is not null && (_throughUtc is null || newest > _throughUtc)) _throughUtc = newest;
            _state.Live(now, liveWritten, newest);
        }

        bool busy = InMarketHours(now);
        var budget = busy ? TimeSpan.Zero : OffHoursBudget;
        int batches = 0;
        int written = 0, fromHistory = 0;
        do
        {
            var step = await BackfillStepAsync(now, todayOnly: busy, cancellationToken);
            if (step is null) break;
            written += step.Value.Written;
            fromHistory += step.Value.FromHistory;
            batches++;
            await Task.Delay(BatchPause, cancellationToken);
        }
        while (started.Elapsed < budget || batches == 0 && busy);

        _state.Backfill(_planned, _done, _current is { } c ? $"{c.Underlying} {c.Day:yyyy-MM-dd}" : null, written, fromHistory,
            _plan is { Count: 0 } && _current is null ? now : null);
    }

    /// <summary>One batch of the backfill; null when there is nothing to do now.</summary>
    private async Task<(int Written, int FromHistory)?> BackfillStepAsync(DateTime now, bool todayOnly, CancellationToken cancellationToken)
    {
        var today = IstTime.DateOf(now);
        using var scope = _scopes.CreateScope();
        var services = scope.ServiceProvider;
        var writer = services.GetRequiredService<OptionChainMinuteWriter>();

        if (_plan is null || now - _plannedUtc > PlanFor) await PlanAsync(services, now, cancellationToken);

        while (true)
        {
            if (_current is null)
            {
                if (_plan is not { Count: > 0 } plan) return null;
                var (u, day) = plan.Peek();
                if (todayOnly && day != today) return null;
                plan.Dequeue();
                var missing = await writer.MissingCapturesAsync(u, day, cancellationToken);
                _current = (u, day, new Queue<OptionChainMinuteWriter.CaptureKey>(missing));
            }

            var (underlying, current, queue) = _current.Value;
            if (queue.Count > 0)
            {
                var batch = new List<OptionChainMinuteWriter.CaptureKey>();
                while (queue.Count > 0 && batch.Count < OptionChainMinuteWriter.BatchCaptures) batch.Add(queue.Dequeue());
                return (await writer.WriteCapturesAsync(batch, cancellationToken), 0);
            }

            // The day's recorded captures are in. What the recorder missed comes
            // from the option history, for a day that has ended.
            _current = null;
            _done++;
            if (current < today && HistoryUnderlyings().Contains(underlying))
            {
                var expiry = await NearestExpiryAsync(services, underlying, current, cancellationToken);
                if (expiry is { } e)
                {
                    int filled = await writer.FillFromHistoryAsync(underlying, current, e, cancellationToken);
                    if (filled > 0) return (0, filled);
                }
            }
        }
    }

    /// <summary>
    /// The days to fill, newest first: every day each kept underlying's chain was
    /// recorded on, and for the history underlyings every trading day since
    /// their first recorded day (a day the recorder missed entirely is not in
    /// the recorded list).
    /// </summary>
    private async Task PlanAsync(IServiceProvider services, DateTime now, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<TradingDbContext>();
        var chain = services.GetRequiredService<OptionChainService>();
        var today = IstTime.DateOf(now);

        var items = new HashSet<(string, DateOnly)>();
        foreach (var underlying in await UnderlyingsAsync(db, cancellationToken))
        {
            if (!OptionChainMinuteWriter.Kept(underlying)) continue;
            var days = (await chain.GetRecordedDaysAsync(underlying, cancellationToken)).Days;
            foreach (var day in days) items.Add((underlying, day));

            if (HistoryUnderlyings().Contains(underlying) && days.Count > 0)
            {
                for (var day = days.Min(); day < today; day = day.AddDays(1))
                    if (IsTradingDay(day)) items.Add((underlying, day));
            }
        }

        _plan = new Queue<(string, DateOnly)>(items
            .OrderByDescending(i => i.Item2)
            .ThenBy(i => UnderlyingCatalog.SortRank(i.Item1))
            .ThenBy(i => i.Item1, StringComparer.Ordinal));
        _planned = _plan.Count;
        _done = 0;
        _plannedUtc = now;
        _logger.LogInformation("Chain minutes: backfill plan of {Days} underlying-days.", _planned);
    }

    /// <summary>Every underlying the snapshot table holds: a loose walk of its (underlying, expiry, time) index.</summary>
    private static async Task<List<string>> UnderlyingsAsync(TradingDbContext db, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        string? previous = null;
        while (true)
        {
            var rows = db.OptionChainSnapshots.AsNoTracking();
            if (previous is not null) rows = rows.Where(x => string.Compare(x.Underlying, previous) > 0);
            var next = await rows.OrderBy(x => x.Underlying).Select(x => x.Underlying).FirstOrDefaultAsync(cancellationToken);
            if (next is null) return names;
            names.Add(next);
            previous = next;
        }
    }

    private static async Task<DateOnly?> NearestExpiryAsync(IServiceProvider services, string underlying, DateOnly day, CancellationToken cancellationToken)
    {
        var history = services.GetService<IndexOptionHistory>();
        if (history is null) return null;
        var expiries = await history.ExpiriesAsync(underlying, cancellationToken);
        return expiries.Where(e => e >= day).Select(e => (DateOnly?)e).FirstOrDefault();
    }

    private IReadOnlySet<string> HistoryUnderlyings()
    {
        var configured = _configuration["OptionChainMetrics:HistoryUnderlyings"];
        var names = string.IsNullOrWhiteSpace(configured)
            ? DefaultHistoryUnderlyings
            : configured.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.Select(n => n.ToUpperInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>NSE's derivatives session, from half an hour before the open to a quarter hour after the close.</summary>
    private bool InMarketHours(DateTime nowUtc)
    {
        try
        {
            var info = _sessions.GetSessionInfo(nowUtc, "NSE", "FO");
            return info.IsTradingDay
                   && nowUtc >= info.SessionOpenUtc.AddMinutes(-30)
                   && nowUtc <= info.SessionCloseUtc.AddMinutes(15);
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private bool IsTradingDay(DateOnly day)
    {
        try
        {
            return _sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO").IsTradingDay;
        }
        catch (NotSupportedException)
        {
            return day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        }
    }
}
