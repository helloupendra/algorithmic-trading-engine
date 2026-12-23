using System.Globalization;
using System.Text;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.LiveTrading;

public sealed record LiveScriptView(
    long UserId,
    string UserName,
    string StrategyName,
    string Display,
    string Mode,
    int Lots,
    string? HaltReason,
    DateTime? HaltedUtc,
    IReadOnlyList<long> RunsToday,
    DateTime? UpdatedUtc,
    string? UpdatedBy);

public sealed record LivePositionView(
    long Id,
    string Mode,
    DateOnly TradingDay,
    long UserId,
    long RunId,
    string StrategyName,
    string Display,
    string Symbol,
    int LotSize,
    int Quantity,
    int BoughtQuantity,
    int SoldQuantity,
    decimal EntryPrice,
    decimal? ExitPrice,
    decimal? PaperEntryPrice,
    decimal? PaperExitPrice,
    string Status,
    string? ExitReason,
    decimal? NetPnl,
    decimal? Charges,
    DateTime OpenedUtc,
    DateTime? ClosedUtc,
    decimal? SlTrigger,
    int? SlQuantity);

public sealed record LiveTotalsView(string Mode, int Trades, int Open, decimal NetPnl);

public sealed record LiveOverview(
    DateOnly Today,
    IReadOnlyList<LiveScriptView> Scripts,
    IReadOnlyList<LivePositionView> Positions,
    IReadOnlyList<LiveTotalsView> Totals,
    bool OrdersEnabled,
    string? BrokerNotReady,
    bool KillSwitchOn,
    string KillSwitchEffect,
    object Rules);

public sealed record LiveEventView(
    long Id,
    DateTime AtUtc,
    string Mode,
    string Kind,
    string Severity,
    long? UserId,
    long? RunId,
    string StrategyName,
    string Display,
    string? Symbol,
    string? Side,
    int? Lots,
    int? Quantity,
    decimal? Price,
    decimal? Bid,
    decimal? Ask,
    decimal? Ltp,
    decimal? IndexPrice,
    int? Attempt,
    string? OrderId,
    string? Tag,
    long? PositionId,
    decimal? Pnl,
    string Message,
    string? DataJson);

/// <summary>The console's side of live trading: the scripts, the switch, the ledger and the log.</summary>
public sealed class LiveTradingDesk(
    TradingDbContext db,
    LiveOrderRouter router,
    ILiveBrokerAccount broker,
    ILiveMarket market,
    LiveTradeLog log,
    IOptionsMonitor<LiveTradingOptions> options,
    IOptionsMonitor<Infrastructure.Providers.Upstox.UpstoxSettings> upstox)
{
    public const int MaxLogLines = 5000;

    /// <summary>How far back a script's last run still lists it.</summary>
    public const int RecentDays = 14;

    public async Task<LiveOverview> OverviewAsync(CancellationToken cancellationToken)
    {
        var today = log.TodayIst;
        var dayStartUtc = IstTime.StartOfDayUtc(today);

        // Scripts that ran in the last two weeks are listed, so a script can be
        // switched before the morning's runs start; a route holds across days.
        var listedFromUtc = IstTime.StartOfDayUtc(today.AddDays(-RecentDays));
        var runs = await db.SimulationRuns.AsNoTracking()
            .Where(x => x.Mode == PaperTradingService.LivePaperMode && x.CreatedUtc >= listedFromUtc)
            .Select(x => new { x.Id, x.UserId, x.StrategyName, x.ParametersJson, x.CreatedUtc })
            .ToListAsync(cancellationToken);
        runs = runs.Where(x => !RecapClock.IsRecap(x.ParametersJson) && !string.IsNullOrWhiteSpace(x.StrategyName)).ToList();

        var routes = await db.LiveRoutes.AsNoTracking().ToListAsync(cancellationToken);

        var keys = runs.Select(x => (x.UserId, x.StrategyName))
            .Concat(routes.Select(x => (x.UserId, x.StrategyName)))
            .Distinct()
            .ToList();
        var userIds = keys.Select(k => k.UserId).Distinct().ToList();
        var users = await db.AppUsers.AsNoTracking().Where(x => userIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.UserName, cancellationToken);

        var scripts = keys.Select(k =>
            {
                var route = routes.FirstOrDefault(r => r.UserId == k.UserId && r.StrategyName == k.StrategyName);
                return new LiveScriptView(
                    k.UserId,
                    users.GetValueOrDefault(k.UserId) ?? $"user {k.UserId}",
                    k.StrategyName,
                    StrategyNames.Display(k.StrategyName),
                    route?.Mode ?? LiveRouteModes.Off,
                    route?.Lots ?? 1,
                    route?.HaltReason,
                    route?.HaltedUtc,
                    runs.Where(r => r.UserId == k.UserId && r.StrategyName == k.StrategyName && r.CreatedUtc >= dayStartUtc).Select(r => r.Id).OrderBy(id => id).ToList(),
                    route?.UpdatedUtc,
                    route?.UpdatedBy);
            })
            .OrderBy(s => s.Mode == LiveRouteModes.Off)
            .ThenBy(s => s.UserName, StringComparer.Ordinal)
            .ThenBy(s => s.Display, StringComparer.Ordinal)
            .ToList();

        var positions = await db.LivePositions.AsNoTracking()
            .Where(x => x.TradingDay == today || x.Status == "Open")
            .OrderByDescending(x => x.Id)
            .ToListAsync(cancellationToken);

        var totals = positions.GroupBy(p => p.Mode)
            .Select(g => new LiveTotalsView(g.Key, g.Count(p => p.Status == "Closed" && p.TradingDay == today), g.Count(p => p.Status == "Open"),
                g.Where(p => p.Status == "Closed" && p.TradingDay == today).Sum(p => p.NetPnl ?? 0m)))
            .ToList();

        var settings = options.CurrentValue;
        return new LiveOverview(
            today,
            scripts,
            positions.Select(View).ToList(),
            totals,
            upstox.CurrentValue.Orders.Enabled,
            await broker.WhyNotReadyAsync(cancellationToken),
            await market.KillSwitchOnAsync(cancellationToken),
            "The kill switch stops every run, closes its paper positions and every routed position in the live record, "
            + "at the bid, tried again until it is closed. No new entry goes while it is on, and an entry order resting at the broker "
            + "is cancelled at once. It is written in this log with who pulled it. \"Close all\" on this page closes the routed "
            + "positions without stopping the runs.",
            new
            {
                price = "BUY at the ask, SELL at the bid (a limit that fills at once)",
                settings.FillWaitSeconds,
                settings.Attempts,
                settings.SquareOffIst,
                settings.MaxQuoteAgeSeconds,
                settings.ReconcileMinutes,
                slPercent = settings.BrokerSl ? settings.BrokerSlPercent : (decimal?)null,
                product = upstox.CurrentValue.Orders.Product,
            });
    }

    public async Task<(LiveRoute? Route, string? Error, string? Note)> SetRouteAsync(long userId, string strategy, string? mode, int lots, string by, CancellationToken cancellationToken)
    {
        strategy = (strategy ?? string.Empty).Trim();
        var parsed = LiveRouteModes.Parse(mode);
        if (parsed is null) return (null, "The mode is Off, Shadow or Live.", null);
        if (lots < 1) return (null, "Lots are 1 or more.", null);
        if (strategy.Length == 0) return (null, "Name the strategy.", null);

        bool known = await db.SimulationRuns.AsNoTracking().AnyAsync(x => x.UserId == userId && x.StrategyName == strategy, cancellationToken)
                     || await db.LiveRoutes.AsNoTracking().AnyAsync(x => x.UserId == userId && x.StrategyName == strategy, cancellationToken);
        if (!known) return (null, $"No run of {strategy} for that account was found.", null);

        var route = await db.LiveRoutes.FirstOrDefaultAsync(x => x.UserId == userId && x.StrategyName == strategy, cancellationToken);
        string before = route is null ? $"{LiveRouteModes.Off}" : $"{route.Mode}, {route.Lots} lot";
        if (route is null)
        {
            route = new LiveRoute { UserId = userId, StrategyName = strategy };
            db.LiveRoutes.Add(route);
        }

        route.Mode = parsed;
        route.Lots = lots;
        route.UpdatedUtc = log.UtcNow;
        route.UpdatedBy = Trim(by, 100);
        await db.SaveChangesAsync(cancellationToken);

        string? note = parsed == LiveRouteModes.Live && !upstox.CurrentValue.Orders.Enabled
            ? "Upstox orders are switched off on the server (UPSTOX_ORDERS_ENABLED), so every live order is refused and logged until they are switched on."
            : null;

        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.OwnerAction,
            Severity = parsed == LiveRouteModes.Live ? LiveTradeSeverity.Warn : LiveTradeSeverity.Info,
            UserId = userId,
            StrategyName = strategy,
            Lots = lots,
            Message = $"{StrategyNames.Display(strategy)} (account {userId}): {before} → {parsed}, {lots} lot. By {by}." + (note is null ? string.Empty : " " + note),
        }, cancellationToken);

        return (route, null, note);
    }

    public async Task<bool> ClearHaltAsync(long userId, string strategy, string by, CancellationToken cancellationToken)
    {
        var route = await db.LiveRoutes.FirstOrDefaultAsync(x => x.UserId == userId && x.StrategyName == strategy, cancellationToken);
        if (route?.HaltReason is null) return false;

        string was = route.HaltReason;
        route.HaltReason = null;
        route.HaltedUtc = null;
        route.UpdatedUtc = log.UtcNow;
        route.UpdatedBy = Trim(by, 100);
        await db.SaveChangesAsync(cancellationToken);
        var gone = await router.CloseGoneAsync(userId, strategy, cancellationToken);

        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.OwnerAction,
            Severity = LiveTradeSeverity.Warn,
            UserId = userId,
            StrategyName = strategy,
            Message = $"{StrategyNames.Display(strategy)}: the stop was cleared by {by} (it was: {was}). New orders go again."
                + (gone.Count > 0 ? $" Upstox no longer shows {string.Join(", ", gone)}: closed in the desk's record, with no P&L (see Upstox for the price)." : string.Empty),
        }, cancellationToken);
        return true;
    }

    /// <summary>Queues a close of every open position of one mode, as the owner asked.</summary>
    public async Task<int> CloseAllAsync(string mode, string by, CancellationToken cancellationToken)
    {
        string venueMode = string.Equals(mode, LiveRouteModes.Live, StringComparison.OrdinalIgnoreCase) || string.Equals(mode, UpstoxVenue.ModeName, StringComparison.OrdinalIgnoreCase)
            ? UpstoxVenue.ModeName
            : ShadowVenue.ModeName;
        var open = await db.LivePositions.AsNoTracking()
            .Where(x => x.Mode == venueMode && x.Status == "Open" && x.Quantity > 0)
            .ToListAsync(cancellationToken);

        await log.WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.OwnerAction,
            Severity = LiveTradeSeverity.Warn,
            Mode = venueMode,
            Message = $"Close all {venueMode} positions, by {by}: {open.Count} position(s) to close.",
        }, cancellationToken);

        foreach (var position in open) router.Close(position, "owner", $"closed by {by}");
        return open.Count;
    }

    public async Task<IReadOnlyList<LiveEventView>> LogAsync(DateOnly day, string? strategy, string? mode, long? afterId, CancellationToken cancellationToken)
    {
        var query = db.LiveTradeEvents.AsNoTracking().Where(x => x.TradingDay == day);
        if (!string.IsNullOrWhiteSpace(strategy)) query = query.Where(x => x.StrategyName == strategy || x.StrategyName == string.Empty);
        if (!string.IsNullOrWhiteSpace(mode)) query = query.Where(x => x.Mode == mode.Trim().ToUpperInvariant() || x.Mode == string.Empty);
        if (afterId is { } after) query = query.Where(x => x.Id > after);

        var rows = await query.OrderBy(x => x.Id).Take(MaxLogLines).ToListAsync(cancellationToken);
        return rows.Select(View).ToList();
    }

    public async Task<IReadOnlyList<DateOnly>> DaysAsync(CancellationToken cancellationToken) =>
        await db.LiveTradeEvents.AsNoTracking()
            .Select(x => x.TradingDay)
            .Distinct()
            .OrderByDescending(x => x)
            .Take(400)
            .ToListAsync(cancellationToken);

    /// <summary>One day's log as a file: CSV (one line per event) or JSON.</summary>
    public async Task<(byte[] Bytes, string ContentType, string FileName)> DownloadAsync(DateOnly day, string? format, CancellationToken cancellationToken)
    {
        var lines = await LogAsync(day, null, null, null, cancellationToken);
        string stamp = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(lines, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            return (json, "application/json", $"openfno-live-log-{stamp}.json");
        }

        var csv = new StringBuilder();
        csv.AppendLine("id,time_ist,mode,kind,severity,script,strategy,run,symbol,side,lots,units,price,bid,ask,ltp,index,attempt,order_id,tag,position,pnl,message,data");
        foreach (var e in lines)
        {
            csv.AppendJoin(',',
                e.Id.ToString(CultureInfo.InvariantCulture),
                IstTime.ToIst(e.AtUtc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                e.Mode, e.Kind, e.Severity, Csv(e.Display), Csv(e.StrategyName),
                e.RunId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Csv(e.Symbol), e.Side ?? string.Empty,
                Num(e.Lots), Num(e.Quantity), Num(e.Price), Num(e.Bid), Num(e.Ask), Num(e.Ltp), Num(e.IndexPrice), Num(e.Attempt),
                Csv(e.OrderId), Csv(e.Tag), Num(e.PositionId), Num(e.Pnl), Csv(e.Message), Csv(e.DataJson));
            csv.AppendLine();
        }

        return (Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray(), "text/csv", $"openfno-live-log-{stamp}.csv");
    }

    private static string Num<T>(T? value) where T : struct, IFormattable =>
        value?.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>Quoted when needed, and a leading = + - @ neutralised so a spreadsheet never runs it as a formula.</summary>
    public static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string v = value;
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max];

    private static LivePositionView View(LivePosition p) => new(
        p.Id, p.Mode, p.TradingDay, p.UserId, p.RunId, p.StrategyName, StrategyNames.Display(p.StrategyName), p.Symbol, p.LotSize,
        p.Quantity, p.BoughtQuantity, p.SoldQuantity, p.EntryPrice, p.ExitPrice, p.PaperEntryPrice, p.PaperExitPrice, p.Status,
        p.ExitReason, p.NetPnl, p.Charges, p.OpenedUtc, p.ClosedUtc, p.SlTrigger, p.SlQuantity);

    private static LiveEventView View(LiveTradeEvent e) => new(
        e.Id, e.AtUtc, e.Mode, e.Kind, e.Severity, e.UserId, e.RunId, e.StrategyName, StrategyNames.Display(e.StrategyName),
        e.Symbol, e.Side, e.Lots, e.Quantity, e.Price, e.Bid, e.Ask, e.Ltp, e.IndexPrice, e.Attempt, e.OrderId, e.Tag,
        e.PositionId, e.Pnl, e.Message, e.DataJson);
}
