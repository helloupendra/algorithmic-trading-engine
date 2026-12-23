using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services.LiveTrading;

/// <summary>
/// Writes the live trading log and sends its alerts. Never throws: a log or
/// an alert that fails must not stop an order from being worked or closed.
/// </summary>
public sealed partial class LiveTradeLog(
    IServiceScopeFactory scopes,
    IOptionsMonitor<LiveTradingOptions> options,
    TimeProvider time,
    ILogger<LiveTradeLog> logger)
{
    private static readonly TimeSpan AlertQuietTime = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, DateTime> _lastAlert = new(StringComparer.Ordinal);

    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    public DateOnly TodayIst => DateOnly.FromDateTime(IstTime.ToIst(UtcNow));

    /// <summary>Writes one line. Its time, day and length are set here; its text is cleaned of anything secret-like.</summary>
    public async Task<LiveTradeEvent?> WriteAsync(LiveTradeEvent line, CancellationToken cancellationToken = default)
    {
        try
        {
            var now = UtcNow;
            if (line.AtUtc == default) line.AtUtc = now;
            line.TradingDay = DateOnly.FromDateTime(IstTime.ToIst(line.AtUtc));
            line.Message = Clean(line.Message, 1000);
            if (line.DataJson is not null) line.DataJson = Clean(line.DataJson, 8000);

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
            db.LiveTradeEvents.Add(line);
            await db.SaveChangesAsync(CancellationToken.None);
            return line;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Live trading log: a {Kind} line could not be written: {Message}", line.Kind, line.Message);
            return null;
        }
    }

    /// <summary>
    /// Tells the owner through the desk's alert path (Telegram and the alerts
    /// table). The same <paramref name="key"/> is quiet for two minutes, so a
    /// stopped feed does not ring once a tick. Shadow alerts are marked SHADOW.
    /// </summary>
    public async Task AlertAsync(string mode, bool error, string title, string message, string key, string? symbol = null, long? runId = null)
    {
        bool shadow = string.Equals(mode, ShadowVenue.ModeName, StringComparison.Ordinal);
        if (shadow && !options.CurrentValue.AlertsInShadow) return;

        var now = UtcNow;
        string throttle = $"{mode}|{key}";
        if (_lastAlert.TryGetValue(throttle, out var last) && now - last < AlertQuietTime) return;
        _lastAlert[throttle] = now;

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetRequiredService<ISystemNotifier>();
            await notifier.NotifyAsync(
                NotificationCategory.Risk,
                error ? NotificationSeverity.Error : NotificationSeverity.Warning,
                (shadow ? "SHADOW · " : "LIVE · ") + title,
                Clean(message, 900) + " (Trade → Live log)",
                symbol: symbol,
                simulationRunId: runId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Live trading alert '{Title}' could not be sent.", title);
        }
    }

    /// <summary>
    /// The kill switch pulled or released, as an owner's action in the live
    /// log, with what it does to the routed scripts.
    /// </summary>
    public Task<LiveTradeEvent?> KillSwitchAsync(bool on, string? by, string? reason) =>
        WriteAsync(new LiveTradeEvent
        {
            Kind = LiveTradeEventKinds.OwnerAction,
            Severity = on ? LiveTradeSeverity.Error : LiveTradeSeverity.Warn,
            Message = on
                ? $"Kill switch PULLED by {by ?? "admin"}{(string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason.Trim()})")}. "
                  + "No new live or shadow entry; an entry order resting at the broker is cancelled at once; "
                  + "each paper close sends its exit at the bid, tried again until it is closed."
                : $"Kill switch released by {by ?? "admin"}{(string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason.Trim()})")}. "
                  + "Entries can go again once runs are started.",
        });

    /// <summary>
    /// Masks what looks like a credential: a JWT, a long opaque token, an IP
    /// address. Order ids, prices and tags survive: the log is useless without
    /// them, and none of them opens anything.
    /// </summary>
    public static string Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = Jwt().Replace(text, "•••");
        s = LongToken().Replace(s, "•••");
        s = Ipv4().Replace(s, "•.•.•.•");
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Jwt();

    [GeneratedRegex(@"\b[A-Za-z0-9_\-]{40,}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex LongToken();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Ipv4();
}
