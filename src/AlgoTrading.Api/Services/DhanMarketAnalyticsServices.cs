using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services;

/// <summary>
/// What the two Dhan analytics loops share: a check every half minute, a scope per
/// run, the setting read on every check (no restart to turn one on), and a failure
/// logged when it starts, when it changes and when it ends, never every poll.
/// </summary>
public abstract class DhanAnalyticsLoop : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);

    private readonly string _name;
    private bool? _saidEnabled;
    private string? _failing;

    protected DhanAnalyticsLoop(IServiceScopeFactory scopes, IMarketSessionService sessions, IOptionsMonitor<DhanSettings> settings, ILogger logger, string name)
    {
        Scopes = scopes;
        Sessions = sessions;
        Settings = settings;
        Logger = logger;
        _name = name;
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
                Logger.LogInformation("Dhan {Name} recorder is {State}.", _name, enabled ? "on" : $"off (Dhan:{_name}:Enabled=false)");
                _saidEnabled = enabled;
            }

            if (enabled)
            {
                try
                {
                    await TickAsync(DateTime.UtcNow, stoppingToken);
                    if (_failing is not null) Logger.LogInformation("Dhan {Name} recorder works again.", _name);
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
                        Logger.LogWarning("Dhan {Name} recorder failed: {Error}. Said once until it recovers or fails differently.", _name, ex.Message);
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
