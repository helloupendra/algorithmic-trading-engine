using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services;

/// <summary>
/// What the Dhan analytics loops share: a check every half minute, a scope per
/// run, the setting read on every check (no restart to turn one on), and a failure
/// logged when it starts, when it changes and when it ends, never every poll.
/// </summary>
public abstract class DhanAnalyticsLoop : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    private readonly string _name;
    private readonly string _noun;
    private bool? _saidEnabled;
    private string? _failing;

    /// <param name="name">The settings section under Dhan ("News", "Technical").</param>
    /// <param name="noun">What the log calls the loop: a "recorder", a "cross-check".</param>
    protected DhanAnalyticsLoop(IServiceScopeFactory scopes, IMarketSessionService sessions, IOptionsMonitor<DhanSettings> settings, ILogger logger, string name,
        string noun = "recorder")
    {
        Scopes = scopes;
        Sessions = sessions;
        Settings = settings;
        Logger = logger;
        _name = name;
        _noun = noun;
    }

    protected IServiceScopeFactory Scopes { get; }
    protected IMarketSessionService Sessions { get; }
    protected IOptionsMonitor<DhanSettings> Settings { get; }
    protected ILogger Logger { get; }

    /// <summary>Whether the loop's switch is on now.</summary>
    protected abstract bool Enabled { get; }

    /// <summary>One check; does nothing when nothing is due.</summary>
    protected abstract Task TickAsync(DateTime nowUtc, CancellationToken ct);

    protected bool IsTradingDay(DateOnly day) => Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "CM").IsTradingDay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            bool enabled = Enabled;
            if (_saidEnabled != enabled)
            {
                Logger.LogInformation("Dhan {Name} {Noun} is {State}.", _name, _noun, enabled ? "on" : $"off (Dhan:{_name}:Enabled=false)");
                _saidEnabled = enabled;
            }

            if (enabled)
            {
                try
                {
                    await TickAsync(DateTime.UtcNow, stoppingToken);
                    if (_failing is not null) Logger.LogInformation("Dhan {Name} {Noun} works again.", _name, _noun);
                    _failing = null;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Not signed in, no plan, Dhan down: said once until it changes.
                    if (_failing != ex.Message)
                        Logger.LogWarning("Dhan {Name} {Noun} failed: {Error}. Said once until it recovers or fails differently.", _name, _noun, ex.Message);
                    _failing = ex.Message;
                }
            }

            try { await Task.Delay(CheckEvery, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}

/// <summary>
/// Dhan's news headlines (₹999 plan): every 5 minutes from 08:00 to 16:00 IST on NSE
/// trading days and every 30 minutes at other times, into <c>dhan_news_items</c>.
/// In the day window the new items about indices, F&amp;O stocks and the watchlist go
/// to Ira's "News" section, the first of the day as the overnight block. Off unless
/// <c>Dhan:News:Enabled</c>.
/// </summary>
public sealed class DhanNewsService : DhanAnalyticsLoop
{
    /// <summary>Items read back for one Ira post at most; a backlog beyond it is passed over, not posted later.</summary>
    public const int MaxBacklog = 200;

    private readonly TelegramSender _telegram;
    private DateTime? _lastPollUtc;

    public DhanNewsService(IServiceScopeFactory scopes, IMarketSessionService sessions, IOptionsMonitor<DhanSettings> settings,
        TelegramSender telegram, ILogger<DhanNewsService> logger)
        : base(scopes, sessions, settings, logger, "News")
    {
        _telegram = telegram;
    }

    protected override bool Enabled => Settings.CurrentValue.News.Enabled;

    protected override async Task TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        var settings = Settings.CurrentValue.News;
        var today = IstTime.DateOf(nowUtc);
        bool inDay = DhanAnalyticsSchedule.InDayWindow(nowUtc, IsTradingDay(today));
        if (!DhanAnalyticsSchedule.NewsDue(nowUtc, _lastPollUtc, DhanAnalyticsSchedule.NewsEvery(settings, inDay))) return;

        // Marked before it runs: a refusal must not make it ask again every half minute.
        _lastPollUtc = nowUtc;
        await using var scope = Scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DhanNewsRecorder>().RecordAsync(nowUtc, ct);

        if (settings.ToIra && inDay && _telegram.IsIraConfigured)
            await PostToIraAsync(scope.ServiceProvider, today, ct);
    }

    /// <summary>
    /// The relevant items stored since the last post, in one message. The first run
    /// ever marks where things stand and posts nothing: the history is not news.
    /// </summary>
    private async Task PostToIraAsync(IServiceProvider services, DateOnly today, CancellationToken ct)
    {
        var store = services.GetRequiredService<IProcessSettingsStore>();
        var db = services.GetRequiredService<TradingDbContext>();
        var mark = DhanNewsMark.FromStored(await store.GetAsync(DhanNewsMark.Key, ct));

        var items = await DhanNewsReader.AfterAsync(db, mark?.ThroughId ?? 0, MaxBacklog + 1, ct);
        if (items.Count == 0) return;
        long through = items[^1].Id;
        if (mark is null || items.Count > MaxBacklog)
        {
            if (items.Count > MaxBacklog) through = await db.DhanNewsItems.MaxAsync(n => n.Id, ct);
            await store.SetAsync(DhanNewsMark.Key, new DhanNewsMark(through, today).Stored, nameof(DhanNewsService), ct);
            return;
        }

        var scope = await services.GetRequiredService<DhanWatchedStocks>().BuildAsync(today, ct);
        var relevant = DhanNewsReader.Tagged(items, scope);
        // The day's first pass (normally the 08:00 poll) covers everything since the evening before.
        bool overnight = mark.Day != today;
        // Saved before the post: a post that fails is lost rather than told twice.
        await store.SetAsync(DhanNewsMark.Key, new DhanNewsMark(through, today).Stored, nameof(DhanNewsService), ct);
        if (relevant.Count > 0)
            _telegram.PostToIra(DhanNewsText.News(relevant, overnight), "News", DhanNewsText.Severity(relevant));
    }
}

/// <summary>
/// Dhan's market movers (₹999 plan): a snapshot on every quarter hour from 09:30 IST to
/// the derivatives close on NSE trading days, eight rankings each, into
/// <c>dhan_market_movers</c>. Ira's "Movers" section gets one compact summary on the
/// hour from 10:00 and one at the close. Off unless <c>Dhan:Movers:Enabled</c>.
/// </summary>
public sealed class DhanMoversService : DhanAnalyticsLoop
{
    private readonly TelegramSender _telegram;
    private DateTime? _lastSlotUtc;

    public DhanMoversService(IServiceScopeFactory scopes, IMarketSessionService sessions, IOptionsMonitor<DhanSettings> settings,
        TelegramSender telegram, ILogger<DhanMoversService> logger)
        : base(scopes, sessions, settings, logger, "Movers")
    {
        _telegram = telegram;
    }

    protected override bool Enabled => Settings.CurrentValue.Movers.Enabled;

    protected override async Task TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        var settings = Settings.CurrentValue.Movers;
        var session = Sessions.GetSessionInfo(IstTime.MiddayUtc(IstTime.DateOf(nowUtc)), "NSE", "FO");
        if (!session.IsTradingDay) return;
        if (DhanAnalyticsSchedule.MoversSlot(nowUtc, session.SessionOpenUtc, session.SessionCloseUtc) is not { } slot || slot == _lastSlotUtc) return;

        // Marked before it runs, as the news poll is.
        _lastSlotUtc = slot;
        await using var scope = Scopes.CreateAsyncScope();
        var recorder = scope.ServiceProvider.GetRequiredService<DhanMoversRecorder>();
        if (await recorder.TakenAsync(slot, ct)) return;

        var report = await recorder.RecordAsync(slot, settings.Limit, ct);
        if (report.Failures.Count > 0)
            Logger.LogInformation("Dhan movers {Slot:HH:mm} IST: {Rows} rows; not taken: {Failures}", IstTime.ToIst(slot), report.Rows, string.Join("; ", report.Failures));

        if (settings.ToIra && DhanAnalyticsSchedule.MoversToIra(slot, session.SessionCloseUtc) && _telegram.IsIraConfigured)
        {
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            var rows = await db.DhanMarketMovers.AsNoTracking().Where(m => m.SnapshotUtc == slot).ToListAsync(ct);
            _telegram.PostToIra(DhanMoversText.Summary(slot, slot == DhanAnalyticsSchedule.LastSlot(session.SessionCloseUtc), rows), "Movers");
        }
    }
}

/// <summary>
/// The daily cross-check of the desk's indicators against Dhan's Technical Data: on an
/// NSE trading day at 16:30 IST (never sooner than 30 minutes after the derivatives
/// close), once, into <c>dhan_technical_checks</c>. A value outside its tolerance sends
/// one alert to Telegram's system channel and Ira's System section. Off unless
/// <c>Dhan:Technical:Enabled</c>.
/// </summary>
/// <remarks>
/// Tried once a day per process, marked before it runs, as the movers are: a refusal
/// (Dhan not signed in) is logged and not repeated every half minute. A restart that
/// evening tries again unless the day is already stored; <c>POST
/// /api/Dhan/technical/cross-check</c> runs it by hand.
/// </remarks>
public sealed class DhanTechnicalCrossCheckService : DhanAnalyticsLoop
{
    private readonly TelegramSender _telegram;
    private DateOnly? _triedDay;

    public DhanTechnicalCrossCheckService(IServiceScopeFactory scopes, IMarketSessionService sessions, IOptionsMonitor<DhanSettings> settings,
        TelegramSender telegram, ILogger<DhanTechnicalCrossCheckService> logger)
        : base(scopes, sessions, settings, logger, "Technical", "cross-check")
    {
        _telegram = telegram;
    }

    protected override bool Enabled => Settings.CurrentValue.Technical.Enabled;

    protected override async Task TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        var settings = Settings.CurrentValue.Technical;
        var day = IstTime.DateOf(nowUtc);
        if (_triedDay == day) return;
        var session = Sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        if (!DhanTechnicalSchedule.Due(nowUtc, settings.CrossCheckAtIst, session.IsTradingDay, session.SessionCloseUtc)) return;

        _triedDay = day;
        await using var scope = Scopes.CreateAsyncScope();
        var check = scope.ServiceProvider.GetRequiredService<DhanTechnicalCrossCheck>();
        if (await check.DoneAsync(day, ct)) return;

        var report = await check.RunAsync(day, nowUtc, ct);
        Logger.LogInformation(
            "Dhan technical cross-check {Day:yyyy-MM-dd}: {Ok} ok, {Mismatch} with an indicator outside tolerance, {Candles} whose candles differ, {Skipped} not compared.",
            day, report.Count(DhanTechnicalComparison.Ok), report.Count(DhanTechnicalComparison.Mismatch),
            report.Count(DhanTechnicalComparison.Candles), report.Count(DhanTechnicalComparison.Skipped));

        if (report.AlertText is { } alert && settings.Alert)
            await _telegram.SendHtmlAsync(alert, TelegramChannel.System, section: null, severity: "warn", ct);
    }
}

/// <summary>
/// The weekly Company Info snapshot of every F&amp;O stock: Saturday from 08:00 IST (Sunday
/// when Saturday trades), into <c>dhan_company_info</c>, each week kept. Off unless
/// <c>Dhan:CompanyInfo:Enabled</c>.
/// </summary>
/// <remarks>
/// One pass a week per process, marked before it runs; a stock that failed is asked again
/// only after a restart that weekend, and the stocks stored are never asked twice.
/// </remarks>
public sealed class DhanCompanyInfoService : DhanAnalyticsLoop
{
    private DateOnly? _triedWeek;

    public DhanCompanyInfoService(IServiceScopeFactory scopes, IMarketSessionService sessions, IOptionsMonitor<DhanSettings> settings,
        ILogger<DhanCompanyInfoService> logger)
        : base(scopes, sessions, settings, logger, "CompanyInfo", "snapshot")
    {
    }

    protected override bool Enabled => Settings.CurrentValue.CompanyInfo.Enabled;

    protected override async Task TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        if (DhanCompanyInfoSchedule.Due(nowUtc, Settings.CurrentValue.CompanyInfo.RunAtIst, IsTradingDay) is not { } weekOf || weekOf == _triedWeek) return;

        _triedWeek = weekOf;
        await using var scope = Scopes.CreateAsyncScope();
        var report = await scope.ServiceProvider.GetRequiredService<DhanCompanyInfoRecorder>().RecordWeekAsync(weekOf, nowUtc, ct);
        Logger.LogInformation(
            "Dhan company info, week of {Week:yyyy-MM-dd}: {Stored} stored now, {Already} stored before, of {Stocks} F&O stocks; {Unmapped} without a Dhan id{UnmappedList}; {Failed} refused{FailedList}.",
            weekOf, report.Stored, report.AlreadyStored, report.Stocks, report.Unmapped.Count, List(report.Unmapped), report.Failures.Count, List(report.Failures));
    }

    private static string List(IReadOnlyList<string> items) =>
        items.Count == 0 ? string.Empty : $" ({string.Join("; ", items.Take(5))}{(items.Count > 5 ? "; …" : string.Empty)})";
}
