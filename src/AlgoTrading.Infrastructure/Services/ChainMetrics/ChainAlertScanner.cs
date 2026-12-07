using System.Globalization;
using System.Net;
using System.Text.Json;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Contracts.OptionChain;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Patterns;
using AlgoTrading.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AlgoTrading.Infrastructure.Services.ChainMetrics;

/// <summary>One alert the scan recorded: its row, its Telegram text, and whether it is to be sent.</summary>
public sealed record RecordedChainAlert(long EventId, string Kind, string Underlying, string Telegram, bool Notify, bool System);

/// <summary>
/// One pass of the option-chain alerts over the stored rows: the straddle band,
/// ATM IV, OI by strike, and the recorder itself. Writes what is new to
/// <c>alert_events</c> (source <see cref="Source"/>), once a day per event.
/// </summary>
/// <remarks>
/// <para>
/// The rules read <c>option_chain_minutes</c> and the index's one-minute bars,
/// so an alert means what the page shows for that minute. Readings start at
/// 09:30 IST, when the band is set: the first quarter hour moves IV and OI on
/// every day, and an alert that fires every day says nothing.
/// </para>
/// <para>
/// An event found more than <see cref="NotifyWindow"/> after it happened (the
/// API was down, or the switch was just turned on) is recorded for the page and
/// not sent: a late message about a break is worse than none.
/// </para>
/// </remarks>
public sealed class ChainAlertScanner
{
    public const string Source = "option-chain";

    /// <summary>An event older than this when first seen is recorded, not sent.</summary>
    public static readonly TimeSpan NotifyWindow = TimeSpan.FromMinutes(5);

    /// <summary>Newest priced minute older than this: the writer is behind, and the IV and OI rules wait.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(3);

    /// <summary>On expiry day ATM IV is left alone in the contract's last hour, where it swings with every tick.</summary>
    public static readonly TimeSpan ExpiryQuietHour = TimeSpan.FromHours(1);

    private static readonly TimeOnly FirstReading = new(9, 30);

    private readonly TradingDbContext _db;
    private readonly ChainMetricsReader _reader;
    private readonly OptionChainService _chain;
    private readonly IMarketSessionService _sessions;
    private readonly ILogger<ChainAlertScanner> _logger;

    public ChainAlertScanner(
        TradingDbContext db,
        ChainMetricsReader reader,
        OptionChainService chain,
        IMarketSessionService sessions,
        ILogger<ChainAlertScanner> logger)
    {
        _db = db;
        _reader = reader;
        _chain = chain;
        _sessions = sessions;
        _logger = logger;
    }

    public async Task<IReadOnlyList<RecordedChainAlert>> ScanAsync(DateTime nowUtc, ChainAlertSettings settings, CancellationToken cancellationToken)
    {
        var found = new List<Pending>();
        foreach (var underlying in settings.Underlyings)
        {
            string exchange = OptionChainService.ExchangeOf(underlying, new OptionChainResponse());
            if (!TryOpen(nowUtc, exchange, out var openUtc)) continue;
            var day = IstTime.DateOf(nowUtc);

            // Index chains are recorded every minute; a stock's near month only a
            // few times a session, so a quiet stock chain is not a stalled recorder.
            if (settings.RecorderStall && UnderlyingCatalog.IsIndex(underlying)) found.AddRange(await StallAsync(underlying, day, nowUtc, openUtc, settings, cancellationToken));

            var firstUtc = IstTime.FromIst(day.ToDateTime(FirstReading));
            if (nowUtc < firstUtc) continue;

            if (settings.BandBreak) found.AddRange(await BandAsync(underlying, day, nowUtc, cancellationToken));
            if (settings.IvJump || settings.OiSurge)
                found.AddRange(await ChainAsync(underlying, day, nowUtc, firstUtc, settings, cancellationToken));
        }

        return await RecordAsync(found, nowUtc, cancellationToken);
    }

    private sealed record Pending(
        string Underlying,
        DateOnly Day,
        string Event,
        string Kind,
        DateTime OccurredUtc,
        string Severity,
        string Title,
        string Message,
        object Metadata,
        bool Fresh,
        bool System);

    // ------------------------------------------------------------------
    // The rules
    // ------------------------------------------------------------------

    private async Task<IEnumerable<Pending>> StallAsync(
        string underlying, DateOnly day, DateTime nowUtc, DateTime openUtc, ChainAlertSettings settings, CancellationToken cancellationToken)
    {
        var after = TimeSpan.FromMinutes(settings.RecorderStallMinutes);
        // The first capture of the day lands within a minute of the open.
        if (nowUtc < openUtc + after + TimeSpan.FromMinutes(1)) return [];

        var last = await _chain.GetLastCaptureUtcAsync(cancellationToken, underlying: underlying, sinceUtc: openUtc);
        if (last is { } at && nowUtc - at < after) return [];

        string since = last is { } l ? $"since {PatternAlertText.IstClock(l)} IST" : "since the open";
        int quiet = (int)Math.Floor((nowUtc - (last ?? openUtc)).TotalMinutes);
        return
        [
            new Pending(underlying, day, "recorder-stall", "recorder-stall", nowUtc, "warning",
                $"{underlying} chain recorder has stopped",
                $"No {underlying} option-chain capture {since} ({quiet} minutes) while the market is open. " +
                "The chain page, its metrics and these alerts have nothing new until it resumes.",
                new { kind = "recorder-stall", lastCaptureUtc = last, minutesQuiet = quiet },
                Fresh: true, System: true),
        ];
    }

    private async Task<IEnumerable<Pending>> BandAsync(string underlying, DateOnly day, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var band = await _reader.GetBandAsync(underlying, day, cancellationToken);
        if (band.State != "set" || band.BreakMultiple is not { } multiple || band.ExpectedMove is not { } e) return [];

        var found = new List<Pending>();
        foreach (bool above in new[] { true, false })
        {
            var at = above ? band.BrokeAboveUtc : band.BrokeBelowUtc;
            var level = above ? band.BreakUpper : band.BreakLower;
            if (at is not { } brokeUtc || level is not { } edge) continue;

            string side = above ? "above" : "below";
            string edgeName = above ? "top" : "bottom";
            string title = $"{underlying} broke {side} the straddle band";
            string message =
                $"{underlying} traded {side} {PatternAlertText.Price(edge)} at {PatternAlertText.IstClock(brokeUtc)} IST, the band's {edgeName}: " +
                $"{PatternAlertText.Price(band.SpotAtSet ?? 0)} at 09:30 {(above ? "+" : "−")} {multiple.ToString("0.00", CultureInfo.InvariantCulture)} × E " +
                $"({PatternAlertText.Price(e)} points, from the {PatternAlertText.Price(band.Straddle ?? 0)} straddle" +
                $"{(band.ExpiryDay ? ", expiry day's wide band" : string.Empty)}). The band held the rest of the day on about 80% of tested sessions.";
            found.Add(new Pending(underlying, day, above ? "band-up" : "band-down", "band-break", brokeUtc, "info", title, message,
                new
                {
                    kind = "band-break",
                    side,
                    level = edge,
                    multiple,
                    expectedMove = e,
                    spotAtSet = band.SpotAtSet,
                    straddle = band.Straddle,
                    expiryDay = band.ExpiryDay,
                    brokeUtc,
                },
                Fresh: nowUtc - brokeUtc <= NotifyWindow + TimeSpan.FromMinutes(1), System: false));
        }

        return found;
    }

    private async Task<IEnumerable<Pending>> ChainAsync(
        string underlying, DateOnly day, DateTime nowUtc, DateTime firstUtc, ChainAlertSettings settings, CancellationToken cancellationToken)
    {
        int lookBack = Math.Max(settings.IvJump ? settings.IvJumpMinutes : 0, settings.OiSurge ? settings.OiSurgeMinutes : 0) + 4;
        var sinceUtc = nowUtc.AddMinutes(-lookBack);
        if (sinceUtc < firstUtc) sinceUtc = firstUtc;

        var recent = await _db.OptionChainMinutes.AsNoTracking()
            .Where(m => m.Underlying == underlying && m.MinuteUtc >= sinceUtc && m.Source != OptionChainMinute.HistorySource && m.ExpiryDate >= day)
            .Select(m => new { m.ExpiryDate, m.MinuteUtc, m.AtmIv })
            .ToListAsync(cancellationToken);
        if (recent.Count == 0) return [];

        var expiry = recent.Min(r => r.ExpiryDate);
        var points = recent.Where(r => r.ExpiryDate == expiry).OrderBy(r => r.MinuteUtc).ToList();
        var newest = DateTime.SpecifyKind(points[^1].MinuteUtc, DateTimeKind.Utc);
        if (nowUtc - newest > FreshFor) return [];

        var found = new List<Pending>();
        string expiryText = expiry.ToString("d MMM", CultureInfo.InvariantCulture);

        var contractClose = ExpiryClock.ExpiryUtc(expiry, UnderlyingCatalog.IsIndex(underlying));
        bool quietHour = expiry == day && newest >= contractClose - ExpiryQuietHour;
        if (settings.IvJump && !quietHour)
        {
            var series = points
                .Where(p => p.AtmIv is { } v && float.IsFinite(v))
                .Select(p => new ChainAlertRules.IvPoint(DateTime.SpecifyKind(p.MinuteUtc, DateTimeKind.Utc), p.AtmIv!.Value))
                .ToList();
            if (ChainAlertRules.IvJump(series, settings.IvJumpMinutes, settings.IvJumpPoints) is { } jump)
            {
                string way = jump.Up ? "up" : "down";
                found.Add(new Pending(underlying, day, $"iv-{way}", "iv-jump", jump.ToUtc, "info",
                    $"{underlying} ATM IV {(jump.Up ? "rose" : "fell")} {Math.Abs(jump.Change):0.0} points",
                    $"{underlying} {expiryText} ATM IV {jump.From:0.00}% at {PatternAlertText.IstClock(jump.FromUtc)} → {jump.To:0.00}% at {PatternAlertText.IstClock(jump.ToUtc)} IST " +
                    $"({(jump.Change >= 0 ? "+" : "−")}{Math.Abs(jump.Change):0.00} points in {(jump.ToUtc - jump.FromUtc).TotalMinutes:0} minutes; threshold {settings.IvJumpPoints:0.##}).",
                    new { kind = "iv-jump", expiry, from = jump.From, to = jump.To, fromUtc = jump.FromUtc, toUtc = jump.ToUtc, threshold = settings.IvJumpPoints },
                    Fresh: nowUtc - jump.ToUtc <= NotifyWindow + TimeSpan.FromMinutes(1), System: false));
            }
        }

        if (settings.OiSurge)
        {
            var target = newest.AddMinutes(-settings.OiSurgeMinutes);
            var earliest = target.AddMinutes(-3);
            var beforeMinute = points
                .Select(p => DateTime.SpecifyKind(p.MinuteUtc, DateTimeKind.Utc))
                .Where(m => m <= target && m >= earliest)
                .DefaultIfEmpty()
                .Max();
            if (beforeMinute != default)
            {
                var rows = await _db.OptionChainMinutes.AsNoTracking()
                    .Where(m => m.Underlying == underlying && m.ExpiryDate == expiry && (m.MinuteUtc == newest || m.MinuteUtc == beforeMinute))
                    .ToListAsync(cancellationToken);
                var now = rows.FirstOrDefault(r => r.MinuteUtc == newest);
                var before = rows.FirstOrDefault(r => r.MinuteUtc == beforeMinute);
                if (now is not null && before is not null)
                {
                    foreach (var surge in ChainAlertRules.OiSurges(before, now, settings.OiSurgeStrikes, settings.OiSurgePercent, settings.OiSurgeSidePercent))
                    {
                        string side = surge.IsCall ? "CE" : "PE";
                        string strike = surge.Strike.ToString("0.##", CultureInfo.InvariantCulture);
                        string what = surge.Build ? "build-up" : "unwind";
                        found.Add(new Pending(underlying, day, ChainAlertRules.OiEvent(surge), "oi-surge", surge.ToUtc, "info",
                            $"{underlying} {strike} {side} OI {what} {Signed(surge.Percent)}%",
                            $"{underlying} {expiryText} {strike} {side}: OI {Lakh(surge.Before)} → {Lakh(surge.Now)} " +
                            $"({Signed(surge.Percent)}%) from {PatternAlertText.IstClock(surge.FromUtc)} to {PatternAlertText.IstClock(surge.ToUtc)} IST, " +
                            $"{surge.SidePercent:0.0}% of the {(surge.IsCall ? "calls'" : "puts'")} OI across the money ±{settings.OiSurgeStrikes} strikes.",
                            new
                            {
                                kind = "oi-surge",
                                expiry,
                                strike = surge.Strike,
                                side,
                                build = surge.Build,
                                before = surge.Before,
                                now = surge.Now,
                                percent = Math.Round(surge.Percent, 1),
                                sidePercent = Math.Round(surge.SidePercent, 2),
                                fromUtc = surge.FromUtc,
                                toUtc = surge.ToUtc,
                            },
                            Fresh: nowUtc - surge.ToUtc <= NotifyWindow + TimeSpan.FromMinutes(1), System: false));
                    }
                }
            }
        }

        return found;
    }

    // ------------------------------------------------------------------
    // Recording
    // ------------------------------------------------------------------

    private async Task<IReadOnlyList<RecordedChainAlert>> RecordAsync(List<Pending> found, DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (found.Count == 0) return [];

        var dayStart = IstTime.StartOfDayUtc(IstTime.DateOf(nowUtc));
        var existing = (await _db.AlertEvents.AsNoTracking()
                .Where(e => e.Source == Source && e.OccurredUtc >= dayStart.AddHours(-1) && e.DedupeKey != null)
                .Select(e => e.DedupeKey!)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        var fresh = new List<(AlertEvent Row, Pending Found)>();
        foreach (var f in found)
        {
            string key = Truncate(ChainAlertRules.DedupeKey(f.Underlying, f.Day, f.Event), 200);
            if (!existing.Add(key)) continue;
            fresh.Add((new AlertEvent
            {
                OccurredUtc = f.OccurredUtc,
                Source = Source,
                Underlying = Truncate(f.Underlying, 40),
                Severity = f.Severity,
                Title = Truncate(f.Title, 200),
                Message = Truncate(f.Message, 1000),
                MetadataJson = JsonSerializer.Serialize(f.Metadata, ChainAlertSettings.Json),
                DeliveredToTelegram = false,
                DedupeKey = key,
            }, f));
        }

        if (fresh.Count == 0) return [];

        var kept = new List<(AlertEvent Row, Pending Found)>();
        _db.AlertEvents.AddRange(fresh.Select(f => f.Row));
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            kept.AddRange(fresh);
        }
        catch (DbUpdateException ex)
        {
            // A second API on this database recorded some first: keep the rest.
            _logger.LogWarning(ex, "Chain alerts: a batch of {Count} collided with existing keys; retrying one by one.", fresh.Count);
            foreach (var f in fresh) _db.Entry(f.Row).State = EntityState.Detached;
            foreach (var f in fresh)
            {
                f.Row.Id = 0;
                _db.AlertEvents.Add(f.Row);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    kept.Add(f);
                }
                catch (DbUpdateException)
                {
                    _db.Entry(f.Row).State = EntityState.Detached;
                }
            }
        }

        return kept.Select(k => new RecordedChainAlert(k.Row.Id, k.Found.Kind, k.Found.Underlying,
            $"<b>{WebUtility.HtmlEncode(k.Found.Title)}</b>\n{WebUtility.HtmlEncode(k.Found.Message)}",
            k.Found.Fresh, k.Found.System)).ToList();
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>The F&amp;O session of the exchange the underlying's options trade on, when it is open now.</summary>
    private bool TryOpen(DateTime nowUtc, string exchange, out DateTime openUtc)
    {
        openUtc = default;
        try
        {
            var info = _sessions.GetSessionInfo(nowUtc, exchange, "FO");
            if (!info.IsTradingDay || nowUtc < info.SessionOpenUtc || nowUtc > info.SessionCloseUtc) return false;
            openUtc = info.SessionOpenUtc;
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static string Signed(double value) =>
        (value >= 0 ? "+" : "−") + Math.Abs(value).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>OI as Indians read it: 12.3 L for 12,30,000.</summary>
    internal static string Lakh(long value) =>
        Math.Abs(value) >= 100_000
            ? (value / 100_000.0).ToString("0.0#", CultureInfo.InvariantCulture) + " L"
            : value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
