using System.Text.Json;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>The two venues, one per mode.</summary>
public sealed class LiveVenues(ShadowVenue shadow, UpstoxVenue live) : ILiveVenues
{
    public ILiveVenue For(string mode) =>
        string.Equals(mode, UpstoxVenue.ModeName, StringComparison.OrdinalIgnoreCase) ? live : shadow;
}

/// <summary>
/// The live desk's clock: the 15:10 square-off, another round for every exit
/// that is not finished, the day's summary line, the match of the whole broker
/// account with the desk every few minutes, and, once at start, the cancel of any desk order a restart left open
/// at the broker.
/// </summary>
public sealed class LiveTradingClock(
    IServiceScopeFactory scopes,
    LiveOrderRouter router,
    ILiveBrokerAccount broker,
    ILiveMarket market,
    LiveTradeLog log,
    IOptionsMonitor<LiveTradingOptions> options,
    ILogger<LiveTradingClock> logger) : BackgroundService
{
    private DateOnly? _squaredOff;
    private DateOnly? _summarised;
    private DateOnly? _signInChecked;
    private DateOnly? _signInReminded;
    private DateTime _lastReconcileUtc = DateTime.MinValue;
    private bool _lookAgain;
    private HashSet<string> _seenOnce = [];
    private readonly Dictionary<string, (string Contract, DateTime AtUtc)> _told = new(StringComparer.Ordinal);
    private readonly HashSet<string> _byHandSaid = new(StringComparer.Ordinal);
    private DateTime? _blindSince;
    private DateTime _blindToldUtc = DateTime.MinValue;
    private bool _startChecked;
    private int _owedExits;
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Looks now instead of at the next tick.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already asked to look.
        }
    }

    /// <summary>Closes a run's live positions whatever became of its paper ones: asked for in the ledger, then worked like every owed exit.</summary>
    public async Task ExitRunAsync(long runId, string reason)
    {
        if (await router.AskExitsAsync(runId, reason) > 0) Wake();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(StartDelay, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Live trading clock failed a tick.");
            }

            await _wake.WaitAsync(TimeSpan.FromSeconds(_owedExits > 0 ? 5 : 15), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    /// <summary>One pass. Public so the tests can drive the clock.</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = log.UtcNow;
        var ist = IstTime.ToIst(now);
        var today = DateOnly.FromDateTime(ist);
        var time = TimeOnly.FromDateTime(ist);
        var settings = options.CurrentValue;

        if (!_startChecked)
        {
            _startChecked = await CancelLeftoverOrdersAsync(cancellationToken);
        }

        if (time >= settings.SignInReminder && time < MarketOpen && _signInReminded != today && await CheckSignInAsync(now, cancellationToken, early: true))
        {
            _signInReminded = today;
        }

        if (time >= MarketOpen && time < settings.SquareOff && _signInChecked != today && await CheckSignInAsync(now, cancellationToken))
        {
            _signInChecked = today;
        }

        if (time >= settings.SquareOff && _squaredOff != today)
        {
            await SquareOffAsync(today, cancellationToken);
            _squaredOff = today;                                 // only once it went: a failed read tries again at the next tick
        }

        _owedExits = await router.RetryExitsAsync(live: _startChecked, cancellationToken);
        await router.WatchSlAsync(live: _startChecked, cancellationToken);

        if (time >= settings.DayEnd && _summarised != today)
        {
            _summarised = today;
            await SummariseAsync(today, cancellationToken);
        }

        if (_lookAgain || now - _lastReconcileUtc >= TimeSpan.FromMinutes(Math.Max(1, settings.ReconcileMinutes)))
        {
            _lastReconcileUtc = now;
            await ReconcileAsync(cancellationToken);
        }
    }

    private static readonly TimeOnly MarketOpen = new(9, 15);

    /// <summary>Lets the API finish starting before the first tick.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A script is Live but Upstox is not ready (no sign-in today, orders off):
    /// said once a day in the market's hours, before an order is blocked by it.
    /// True when today's check is done; false to look again (no Live script yet).
    /// </summary>
    /// <param name="early">Before the open: a reminder with time left to sign in. The check at 09:15 says it again when nothing was done.</param>
    public async Task<bool> CheckSignInAsync(DateTime now, CancellationToken cancellationToken, bool early = false)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var live = await db.LiveRoutes.AsNoTracking().Where(x => x.Mode == LiveRouteModes.Live)
            .Select(x => x.StrategyName).ToListAsync(cancellationToken);
        if (live.Count == 0) return false;
        // Before the open the question is whether the market opens today at all.
        var session = early ? IstTime.FromIst(IstTime.ToIst(now).Date + MarketOpen.ToTimeSpan() + TimeSpan.FromMinutes(1)) : now;
        if (market.WhyClosed(IndexSymbol, session) is not null) return true;

        string? why = await broker.WhyNotReadyAsync(cancellationToken);
        if (why is null) return true;

        string names = string.Join(", ", live.Distinct().Select(Domain.Constants.StrategyNames.Display));
        string message = $"{names} {(live.Count == 1 ? "is" : "are")} set to Live, but {why} "
            + (early ? $"Fix it before {MarketOpen:HH\\:mm} IST (System → Connectors → Upstox): " : string.Empty)
            + $"{(early ? "no" : "No")} live order can go until this is fixed; paper goes on.";
        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.Problem,
            Severity = early ? LiveTradeSeverity.Warn : LiveTradeSeverity.Error,
            Mode = UpstoxVenue.ModeName,
            Message = message,
        }, cancellationToken);
        await log.AlertAsync(UpstoxVenue.ModeName, error: !early, early ? "Upstox needs you before the open" : "Upstox not ready for live scripts",
            message, early ? "sign-in-early" : "sign-in");
        return true;
    }

    private const string IndexSymbol = "NSE:NIFTY50-INDEX";

    /// <summary>Every routed position still open: closed now, by the same price rule, and tried until it is closed.</summary>
    public async Task<int> SquareOffAsync(DateOnly today, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var open = await db.LivePositions.AsNoTracking()
            .Where(x => x.Status == "Open" && x.Quantity > 0)
            .ToListAsync(cancellationToken);

        foreach (var position in open)
            router.Close(position, "square-off", $"square-off at {options.CurrentValue.SquareOffIst} IST");

        if (open.Count > 0)
        {
            await log.WriteAsync(new LiveTradeEvent
            {
                Kind = LiveTradeEventKinds.Exit,
                Severity = LiveTradeSeverity.Info,
                Mode = string.Join("+", open.Select(x => x.Mode).Distinct()),
                Message = $"{options.CurrentValue.SquareOffIst} IST square-off: closing {open.Count} open position(s). No new entry until tomorrow.",
            }, cancellationToken);
        }

        return open.Count;
    }

    /// <summary>The day's line per script and mode: trades, P&amp;L after charges, orders, fills and misses.</summary>
    public async Task SummariseAsync(DateOnly today, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        // Once a day, also across a restart after the day end.
        if (await db.LiveTradeEvents.AsNoTracking().AnyAsync(x => x.TradingDay == today && x.Kind == LiveTradeEventKinds.DayEnd, cancellationToken)) return;

        var lines = await db.LiveTradeEvents.AsNoTracking()
            .Where(x => x.TradingDay == today && x.Mode != string.Empty && x.Kind != LiveTradeEventKinds.DayEnd)
            .Select(x => new { x.Mode, x.UserId, x.StrategyName, x.Kind })
            .ToListAsync(cancellationToken);
        if (lines.Count == 0) return;

        var positions = await db.LivePositions.AsNoTracking()
            .Where(x => x.TradingDay == today)
            .ToListAsync(cancellationToken);

        foreach (var group in lines.Where(x => x.StrategyName.Length > 0).GroupBy(x => (x.Mode, x.UserId, x.StrategyName)))
        {
            var mine = positions.Where(p => p.Mode == group.Key.Mode && p.UserId == group.Key.UserId && p.StrategyName == group.Key.StrategyName).ToList();
            var closed = mine.Where(p => p.Status == "Closed").ToList();
            decimal net = closed.Sum(p => p.NetPnl ?? 0m);
            int open = mine.Count(p => p.Status == "Open");
            int sent = group.Count(x => x.Kind == LiveTradeEventKinds.OrderSent);
            int fills = group.Count(x => x.Kind == LiveTradeEventKinds.Fill);
            int misses = group.Count(x => x.Kind == LiveTradeEventKinds.Miss);
            int problems = group.Count(x => x.Kind is LiveTradeEventKinds.Problem or LiveTradeEventKinds.Reject or LiveTradeEventKinds.Error);

            await log.WriteAsync(new LiveTradeEvent
            {
                Kind = LiveTradeEventKinds.DayEnd,
                Severity = open > 0 ? LiveTradeSeverity.Error : LiveTradeSeverity.Info,
                Mode = group.Key.Mode,
                UserId = group.Key.UserId,
                StrategyName = group.Key.StrategyName,
                Pnl = net,
                Message = $"{Domain.Constants.StrategyNames.Display(group.Key.StrategyName)}: day closed. {closed.Count} trade(s), net {LiveOrderRouter.Rs(net)} after charges; "
                          + $"{sent} order(s) sent, {fills} fill(s), {misses} miss(es), {problems} problem line(s)."
                          + (open > 0 ? $" {open} position(s) STILL OPEN." : string.Empty),
                DataJson = JsonSerializer.Serialize(new { trades = closed.Count, net, sent, fills, misses, problems, open }),
            }, cancellationToken);

            if (open > 0)
            {
                await log.AlertAsync(group.Key.Mode, error: true, $"{group.Key.StrategyName}: position open after the close",
                    $"{open} position(s) still open at {options.CurrentValue.DayEndIst} IST.", $"dayend|{group.Key.UserId}|{group.Key.StrategyName}");
            }
        }
    }

    /// <summary>A difference that stays is said again this often.</summary>
    private static readonly TimeSpan RemindAfter = TimeSpan.FromMinutes(10);

    /// <summary>How long the match may fail to run, with a live position open, before the owner is told.</summary>
    private static readonly TimeSpan BlindLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Matches the whole Upstox account against the live ledger
    /// (<see cref="LiveMatch"/>), also when the ledger is empty: a position
    /// nobody recorded is the one that matters most. A difference is believed
    /// when two looks in a row show it, never in a contract with an order out.
    /// Then it is logged, alerted, and its scripts stop taking new orders until
    /// the owner clears them. True while nothing is wrong.
    /// </summary>
    public async Task<bool> ReconcileAsync(CancellationToken cancellationToken)
    {
        _lookAgain = false;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var now = log.UtcNow;
        var today = log.TodayIst;
        var ledger = db.LivePositions.AsNoTracking().Where(x => x.Mode == UpstoxVenue.ModeName && (x.Status == "Open" || x.TradingDay == today));

        var held = await ledger.ToListAsync(cancellationToken);
        if (held.Count == 0)
        {
            if (market.WhyClosed(IndexSymbol, now) is not null) return true;
            // An order sent today counts too: its script may have been switched off since.
            if (!await db.LiveRoutes.AsNoTracking().AnyAsync(x => x.Mode == LiveRouteModes.Live, cancellationToken)
                && !await db.LiveTradeEvents.AsNoTracking().AnyAsync(x => x.TradingDay == today && x.Mode == UpstoxVenue.ModeName && x.Tag != null, cancellationToken))
                return true;
        }

        var atWork = router.ContractsAtWork();
        IReadOnlyList<BrokerContract> account = [];
        string? unread = await broker.WhyNotReadyAsync(cancellationToken);
        if (unread is null)
        {
            try
            {
                account = await broker.ContractsAsync(held.Select(x => x.Symbol).Union(atWork, StringComparer.Ordinal).ToList(),
                    held.Where(x => x.Status == "Open" && x.SlTag is not null).Select(x => x.SlTag!).ToHashSet(StringComparer.Ordinal), cancellationToken);
                unread = held.Where(x => x.TradingDay == today && x.Status == "Open").Select(x => x.Symbol)
                    .FirstOrDefault(s => account.All(c => c.Name != s)) is { } missing ? $"Upstox's contract list does not have {missing}." : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Live match: the Upstox account was not read.");
                unread = $"the account could not be read ({ex.Message}).";
            }
        }

        if (unread is not null)
        {
            await BlindAsync(held.Count(x => x.Status == "Open"), unread, now, cancellationToken);
            return true;
        }

        _blindSince = null;
        held = await ledger.ToListAsync(cancellationToken);      // after the account: what was booked meanwhile counts
        // A position of an earlier day in a contract Upstox no longer lists: it has expired, so none is held.
        account = [.. account, .. held.Where(x => x.TradingDay < today && account.All(c => c.Name != x.Symbol)).Select(x => x.Symbol).Distinct()
            .Select(s => new BrokerContract(s, 0m, 0m, [], null))];
        var moving = atWork.Union(router.ContractsAtWork(), StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var found = LiveMatch.Compare(account.Where(c => !moving.Contains(c.Name)), held, today).ToList();

        var sure = found.Where(x => _seenOnce.Contains(x.Text)).ToList();
        _seenOnce = found.Select(x => x.Text).ToHashSet(StringComparer.Ordinal);
        _lookAgain = moving.Count > 0 || sure.Count < found.Count;

        foreach (var hand in sure.Where(x => !x.Wrong && _byHandSaid.Add($"{today}|{x.Contract}")))
        {
            await log.WriteAsync(new LiveTradeEvent
            {
                Kind = LiveTradeEventKinds.Reconcile,
                Severity = LiveTradeSeverity.Info,
                Mode = UpstoxVenue.ModeName,
                Message = hand.Text + ".",
            }, cancellationToken);
        }

        var wrong = sure.Where(x => x.Wrong).ToList();
        foreach (var gone in _told.Where(t => !moving.Contains(t.Value.Contract) && found.All(x => x.Text != t.Key)).Select(t => t.Key).ToList())
        {
            _told.Remove(gone);
            await log.WriteAsync(new LiveTradeEvent
            {
                Kind = LiveTradeEventKinds.Reconcile,
                Severity = LiveTradeSeverity.Info,
                Mode = UpstoxVenue.ModeName,
                Message = $"No longer so: {gone}. A script stopped for it goes on once it is cleared on Trade → Live.",
            }, cancellationToken);
        }

        var say = wrong.Where(x => !_told.TryGetValue(x.Text, out var last) || now - last.AtUtc >= RemindAfter).ToList();
        if (say.Count == 0) return wrong.Count == 0;

        var stopped = new List<string>();
        foreach (var difference in say.Where(x => !_told.ContainsKey(x.Text)))
        {
            // Stopped once: when the owner clears it with the difference still there, that is the owner's decision.
            foreach (var (userId, strategy) in await ScriptsOfAsync(db, difference, held, today, cancellationToken))
            {
                await router.HaltAsync(userId, strategy, UpstoxVenue.ModeName, $"broker and desk disagree: {difference.Text}");
                stopped.Add(Domain.Constants.StrategyNames.Display(strategy));
            }
        }

        foreach (var difference in say) _told[difference.Text] = (difference.Contract, now);

        string text = string.Join("; ", say.Select(x => x.Text));
        string todo = string.Join(" ", say.Select(x => x.Todo).Distinct());
        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.Reconcile,
            Severity = LiveTradeSeverity.Error,
            Mode = UpstoxVenue.ModeName,
            Message = $"Broker and desk disagree: {text}. {todo}"
                + (stopped.Count > 0 ? $" New orders of {string.Join(", ", stopped.Distinct())} wait until cleared on Trade → Live." : string.Empty),
        }, cancellationToken);
        await log.AlertAsync(UpstoxVenue.ModeName, error: true, "Broker and desk disagree", $"{text}. {todo}", $"reconcile|{text}");
        return false;
    }

    /// <summary>The scripts a difference belongs to: by the ledger, by the tags in the log, else every Live script.</summary>
    private static async Task<List<(long UserId, string Strategy)>> ScriptsOfAsync(
        TradingDbContext db, MatchNote difference, List<LivePosition> held, DateOnly today, CancellationToken cancellationToken)
    {
        var scripts = held.Where(x => x.Symbol == difference.Contract).Select(x => (x.UserId, x.StrategyName)).ToList();
        if (difference.Tags.Count > 0)
        {
            var tags = difference.Tags;
            var sent = await db.LiveTradeEvents.AsNoTracking()
                .Where(x => x.TradingDay == today && x.Tag != null && tags.Contains(x.Tag) && x.UserId != null && x.StrategyName != string.Empty)
                .Select(x => new { x.UserId, x.StrategyName }).Distinct().ToListAsync(cancellationToken);
            scripts.AddRange(sent.Select(x => (x.UserId!.Value, x.StrategyName)));
        }

        if (scripts.Count == 0)
        {
            var live = await db.LiveRoutes.AsNoTracking().Where(x => x.Mode == LiveRouteModes.Live)
                .Select(x => new { x.UserId, x.StrategyName }).ToListAsync(cancellationToken);
            scripts.AddRange(live.Select(x => (x.UserId, x.StrategyName)));
        }

        return scripts.Distinct().ToList();
    }

    /// <summary>The match could not run. Said when a live position is open and it stays so for minutes.</summary>
    private async Task BlindAsync(int open, string why, DateTime now, CancellationToken cancellationToken)
    {
        if (open == 0 || market.WhyClosed(IndexSymbol, now) is not null)
        {
            _blindSince = null;
            return;
        }

        _blindSince ??= now;
        if (now - _blindSince < BlindLimit || now - _blindToldUtc < RemindAfter) return;
        _blindToldUtc = now;
        string message = $"{open} live position(s) are open and have not been matched with Upstox for {(now - _blindSince.Value).TotalMinutes:0} min: {why}";
        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.Problem,
            Severity = LiveTradeSeverity.Error,
            Mode = UpstoxVenue.ModeName,
            Message = message,
        }, cancellationToken);
        await log.AlertAsync(UpstoxVenue.ModeName, error: true, "Upstox account not read", message, "reconcile-blind");
    }

    /// <summary>True when this is done; false to look again at the next tick. Live exits are not tried again before it is.</summary>
    private async Task<bool> CancelLeftoverOrdersAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        if (!await db.LiveRoutes.AsNoTracking().AnyAsync(x => x.Mode == LiveRouteModes.Live, cancellationToken)
            && !await db.LivePositions.AsNoTracking().AnyAsync(x => x.Mode == UpstoxVenue.ModeName && x.Status == "Open", cancellationToken)) return true;
        if (await broker.WhyNotReadyAsync(cancellationToken) is not null) return false;
        if (router.Pending > 0) return false;                    // an order out now is not a leftover

        try
        {
            // The SL orders in the ledger stay: they are what held the positions while the desk was down.
            var keep = await db.LivePositions.AsNoTracking().Where(x => x.Mode == UpstoxVenue.ModeName && x.Status == "Open" && x.SlTag != null)
                .Select(x => x.SlTag!).ToListAsync(cancellationToken);
            int cancelled = await broker.CancelOpenDeskOrdersAsync(keep.ToHashSet(StringComparer.Ordinal), cancellationToken);
            if (cancelled > 0)
            {
                await log.WriteAsync(new LiveTradeEvent
                {
                    Kind = LiveTradeEventKinds.Cancel,
                    Severity = LiveTradeSeverity.Warn,
                    Mode = UpstoxVenue.ModeName,
                    Message = $"At start the desk found {cancelled} of its own order(s) still open at Upstox (left by a restart) and cancelled them.",
                }, cancellationToken);
                await log.AlertAsync(UpstoxVenue.ModeName, error: false, "Open orders cancelled at start",
                    $"{cancelled} desk order(s) left open by a restart were cancelled.", "start-cancel");
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Live start: open desk orders not checked.");
            return false;
        }
    }
}
