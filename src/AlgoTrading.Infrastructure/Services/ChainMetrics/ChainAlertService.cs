using AlgoTrading.Infrastructure.Patterns;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>What the chain alerts last did, for the page; counters are since the API started.</summary>
public sealed record ChainAlertSnapshot(
    bool Enabled,
    DateTime? LastScanUtc,
    int LastRecorded,
    DateTime? LastErrorUtc,
    string? LastError,
    string? SettingsProblem,
    int TelegramSent,
    int TelegramSuppressed,
    int TelegramFailed,
    string? LastTelegramProblem);

public sealed class ChainAlertState
{
    private readonly object _gate = new();
    private ChainAlertSnapshot _snapshot = new(true, null, 0, null, null, null, 0, 0, 0, null);

    public ChainAlertSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_gate) _snapshot = _snapshot with { Enabled = enabled };
    }

    public void Scanned(DateTime nowUtc, int recorded, string? settingsProblem)
    {
        lock (_gate) _snapshot = _snapshot with { LastScanUtc = nowUtc, LastRecorded = recorded, SettingsProblem = settingsProblem };
    }

    public void Failed(DateTime nowUtc, string error)
    {
        lock (_gate) _snapshot = _snapshot with { LastErrorUtc = nowUtc, LastError = error };
    }

    public void Sent()
    {
        lock (_gate) _snapshot = _snapshot with { TelegramSent = _snapshot.TelegramSent + 1 };
    }

    public void Suppressed(string reason)
    {
        lock (_gate) _snapshot = _snapshot with { TelegramSuppressed = _snapshot.TelegramSuppressed + 1, LastTelegramProblem = reason };
    }

    public void SendFailed(string reason)
    {
        lock (_gate) _snapshot = _snapshot with { TelegramFailed = _snapshot.TelegramFailed + 1, LastTelegramProblem = reason };
    }
}

/// <summary>
/// Runs <see cref="ChainAlertScanner"/> every <see cref="Interval"/> while an
/// options market is open, and sends what it records: the market alerts to the
/// channel <c>OptionChainAlerts:TelegramChannel</c> names (else the candle
/// patterns' channel), a stalled recorder to the system channel.
/// </summary>
/// <remarks>
/// The rules' switches and thresholds are read from <c>system_settings</c>
/// (<see cref="ChainAlertSettings.Key"/>) on every scan, so a change on the page
/// applies at the next one. At most <see cref="MaxMessages"/> market messages
/// in <see cref="MessageWindow"/>; the rest are on the page only. Off with
/// <c>OptionChainAlerts:Enabled=false</c>, for a second API on a database
/// another already watches.
/// </remarks>
public sealed class ChainAlertService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public const int MaxMessages = 4;
    public static readonly TimeSpan MessageWindow = TimeSpan.FromMinutes(5);
    public const string ChannelKey = "OptionChainAlerts:TelegramChannel";

    private readonly IServiceScopeFactory _scopes;
    private readonly ChainAlertState _state;
    private readonly TelegramSender _telegram;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ChainAlertService> _logger;
    private readonly TimeProvider _time;
    private readonly SlidingWindowLimiter _limiter = new(MaxMessages, MessageWindow);
    private string? _loggedProblem;

    public ChainAlertService(
        IServiceScopeFactory scopes,
        ChainAlertState state,
        TelegramSender telegram,
        IConfiguration configuration,
        ILogger<ChainAlertService> logger,
        TimeProvider? time = null)
    {
        _scopes = scopes;
        _state = state;
        _telegram = telegram;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The market alerts' channel: <c>OptionChainAlerts:TelegramChannel</c>, else the patterns'.</summary>
    public static TelegramChannel MarketChannel(IConfiguration configuration, out string? problem) =>
        AlertChannel.Read(configuration, out problem, ChannelKey, AlertChannel.PatternsKey);

    /// <summary>The settings stored for the page, or the defaults.</summary>
    public static async Task<(ChainAlertSettings Settings, string? Problem)> ReadSettingsAsync(TradingDbContext db, CancellationToken cancellationToken)
    {
        var raw = await db.SystemSettings.AsNoTracking()
            .Where(s => s.Key == ChainAlertSettings.Key)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(cancellationToken);
        var settings = ChainAlertSettings.Parse(raw, out var problem);
        return (settings, problem);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool enabled = AlertSwitch.Read(_configuration, true, out var problem, "OptionChainAlerts:Enabled");
        _state.SetEnabled(enabled);
        if (problem is not null) _logger.LogWarning("Chain alerts: {Problem}", problem);
        if (!enabled)
        {
            _logger.LogInformation("Chain alerts are off (OptionChainAlerts:Enabled=false).");
            return;
        }

        try { await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await ScanOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Chain alerts: scan failed.");
                _state.Failed(_time.GetUtcNow().UtcDateTime, ex.Message);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try { return await timer.WaitForNextTickAsync(stoppingToken); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task ScanOnceAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var (settings, problem) = await ReadSettingsAsync(db, cancellationToken);
        if (problem is not null && problem != _loggedProblem) _logger.LogWarning("Chain alerts: {Problem}", problem);
        _loggedProblem = problem;

        var scanner = scope.ServiceProvider.GetRequiredService<ChainAlertScanner>();
        var recorded = await scanner.ScanAsync(now, settings, cancellationToken);
        _state.Scanned(now, recorded.Count, problem);
        if (recorded.Count == 0) return;

        _logger.LogInformation("Chain alerts: recorded {Count} ({Kinds}).", recorded.Count,
            string.Join(", ", recorded.Select(r => $"{r.Underlying} {r.Kind}")));
        await DeliverAsync(db, recorded, settings, cancellationToken);
    }

    private async Task DeliverAsync(TradingDbContext db, IReadOnlyList<RecordedChainAlert> recorded, ChainAlertSettings settings, CancellationToken cancellationToken)
    {
        var delivered = new List<long>();
        foreach (var alert in recorded.Where(r => r.Notify))
        {
            // The recorder's health is the desk's business and goes whatever
            // the market alerts' switch says; the market alerts follow it.
            if (!alert.System && !settings.Telegram)
            {
                _state.Suppressed("Telegram is off in the chain alert settings; recorded on the page only.");
                continue;
            }

            if (!_telegram.IsConfigured)
            {
                _state.Suppressed("Telegram is not configured (Telegram:BotToken / Telegram:ChatId).");
                return;
            }

            if (!alert.System && !_limiter.TryAcquire(_time.GetUtcNow().UtcDateTime))
            {
                _state.Suppressed($"More than {MaxMessages} chain alerts in {MessageWindow.TotalMinutes:0} minutes; the rest are on the page only.");
                continue;
            }

            var channel = alert.System ? TelegramChannel.System : MarketChannel(_configuration, out _);
            if (!await _telegram.SendHtmlAsync(alert.Telegram, channel, "Option chain", alert.System ? "warning" : "info", cancellationToken))
            {
                _state.SendFailed("Telegram refused or could not be reached; see the API log.");
                continue;
            }

            _state.Sent();
            delivered.Add(alert.EventId);
        }

        if (delivered.Count == 0) return;
        var rows = await db.AlertEvents.Where(e => delivered.Contains(e.Id)).ToListAsync(cancellationToken);
        foreach (var row in rows) row.DeliveredToTelegram = true;
        await db.SaveChangesAsync(cancellationToken);
    }
}
