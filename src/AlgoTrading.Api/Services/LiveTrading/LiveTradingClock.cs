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
/// that is not finished, the day's summary line, the broker/desk match every few
/// minutes, and, once at start, the cancel of any desk order a restart left open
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
    private DateTime _lastReconcileUtc = DateTime.MinValue;
    private string? _lastMismatch;
    private bool _startChecked;
    private int _owedExits;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the API finish starting.
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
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

            await Task.Delay(TimeSpan.FromSeconds(_owedExits > 0 ? 5 : 15), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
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

        if (time >= settings.DayEnd && _summarised != today)
        {
            _summarised = today;
            await SummariseAsync(today, cancellationToken);
        }

        if (now - _lastReconcileUtc >= TimeSpan.FromMinutes(Math.Max(1, settings.ReconcileMinutes)))
        {
            _lastReconcileUtc = now;
            await ReconcileAsync(cancellationToken);
        }
    }

    private static readonly TimeOnly MarketOpen = new(9, 15);

    /// <summary>
    /// A script is Live but Upstox is not ready (no sign-in today, orders off):
    /// said once a day in the market's hours, before an order is blocked by it.
    /// True when today's check is done; false to look again (no Live script yet).
    /// </summary>
    public async Task<bool> CheckSignInAsync(DateTime now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var live = await db.LiveRoutes.AsNoTracking().Where(x => x.Mode == LiveRouteModes.Live)
            .Select(x => x.StrategyName).ToListAsync(cancellationToken);
        if (live.Count == 0) return false;
        if (market.WhyClosed(IndexSymbol, now) is not null) return true;

        string? why = await broker.WhyNotReadyAsync(cancellationToken);
        if (why is null) return true;

        string names = string.Join(", ", live.Distinct().Select(Domain.Constants.StrategyNames.Display));
        string message = $"{names} {(live.Count == 1 ? "is" : "are")} set to Live, but {why} No live order can go until this is fixed; paper goes on.";
        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.Problem,
            Severity = LiveTradeSeverity.Error,
            Mode = UpstoxVenue.ModeName,
            Message = message,
        }, cancellationToken);
        await log.AlertAsync(UpstoxVenue.ModeName, error: true, "Upstox not ready for live scripts", message, "sign-in");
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

    /// <summary>
    /// Matches what Upstox holds against the live ledger, for every contract
    /// the desk holds or held today. A difference is logged, alerted, and the
    /// scripts in that contract stop taking new orders until the owner clears them.
    /// </summary>
    public async Task<bool> ReconcileAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var today = log.TodayIst;
        var held = await db.LivePositions.AsNoTracking()
            .Where(x => x.Mode == UpstoxVenue.ModeName && (x.Status == "Open" || x.TradingDay == today))
            .ToListAsync(cancellationToken);
        bool anyLiveRoute = await db.LiveRoutes.AsNoTracking().AnyAsync(x => x.Mode == LiveRouteModes.Live, cancellationToken);
        if (held.Count == 0 && !anyLiveRoute) return true;
        if (held.Count == 0) return true;
        if (await broker.WhyNotReadyAsync(cancellationToken) is not null) return true;

        var symbols = held.Select(x => x.Symbol).Distinct(StringComparer.Ordinal).ToList();
        IReadOnlyDictionary<string, decimal> atBroker;
        try
        {
            atBroker = await broker.NetPositionsAsync(symbols, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Live reconcile: Upstox positions not read.");
            return true;
        }

        var differences = new List<string>();
        foreach (var symbol in symbols)
        {
            decimal desk = held.Where(x => x.Symbol == symbol && x.Status == "Open").Sum(x => x.Quantity);
            decimal at = atBroker.TryGetValue(symbol, out var q) ? q : 0m;
            if (desk != at) differences.Add($"{symbol}: Upstox holds {at:0}, the desk {desk:0}");
        }

        if (differences.Count == 0)
        {
            _lastMismatch = null;
            return true;
        }

        string signature = string.Join("; ", differences);
        if (signature == _lastMismatch) return false;
        _lastMismatch = signature;

        var scripts = held.Where(x => differences.Any(d => d.StartsWith(x.Symbol + ":", StringComparison.Ordinal)))
            .Select(x => (x.UserId, x.StrategyName)).Distinct().ToList();
        foreach (var (userId, strategy) in scripts)
        {
            var route = await db.LiveRoutes.FirstOrDefaultAsync(x => x.UserId == userId && x.StrategyName == strategy, cancellationToken);
            if (route is not null && route.HaltReason is null)
            {
                route.HaltReason = $"LIVE: broker and desk disagree ({signature})";
                if (route.HaltReason.Length > 500) route.HaltReason = route.HaltReason[..500];
                route.HaltedUtc = log.UtcNow;
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);

        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.Reconcile,
            Severity = LiveTradeSeverity.Error,
            Mode = UpstoxVenue.ModeName,
            Message = $"Broker and desk disagree: {signature}. New orders of {string.Join(", ", scripts.Select(s => s.StrategyName))} wait until it is cleared on Trade → Live.",
        }, cancellationToken);
        await log.AlertAsync(UpstoxVenue.ModeName, error: true, "Broker and desk disagree", signature, "reconcile");
        return false;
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
            int cancelled = await broker.CancelOpenDeskOrdersAsync(cancellationToken);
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
