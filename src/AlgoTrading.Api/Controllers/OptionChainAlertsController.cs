using System.Text.Json;
using AlgoTrading.Api.Security;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Constants;
using AlgoTrading.Infrastructure.Patterns;
using AlgoTrading.Infrastructure.Persistence;
using AlgoTrading.Infrastructure.Services;
using AlgoTrading.Infrastructure.Services.ChainMetrics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AlgoTrading.Api.Controllers;

/// <summary>One option-chain alert, as the page lists it.</summary>
public sealed record ChainAlertEventDto(
    long Id,
    DateTime OccurredUtc,
    string Underlying,
    string Kind,
    string Severity,
    string Title,
    string Message,
    bool DeliveredToTelegram,
    JsonElement? Detail);

/// <summary>The alerts' settings, the day's alerts, and whether they reach Telegram.</summary>
public sealed record ChainAlertsResponse(
    ChainAlertSettings Settings,
    string? SettingsProblem,
    bool CanEdit,
    bool ServiceEnabled,
    DateTime? LastScanUtc,
    string? LastError,
    DateTime? LastErrorUtc,
    bool TelegramConfigured,
    string MarketChannel,
    int MaxMessages,
    int MessageWindowMinutes,
    int TelegramSent,
    int TelegramSuppressed,
    string? LastTelegramProblem,
    IReadOnlyList<ChainAlertEventDto> Events);

/// <summary>
/// The option-chain alerts: the straddle band broken, an ATM IV jump, an OI
/// surge at a strike, and the chain recorder stalling in market hours. Everyone
/// with the market-data grant reads them; only an admin changes the settings,
/// which are the desk's, not a user's.
/// </summary>
[Authorize]
[RequireModule(PlatformModules.MarketData)]
[ApiController]
[Route("api/OptionChain/alerts")]
public class OptionChainAlertsController : ControllerBase
{
    private readonly TradingDbContext _db;
    private readonly ChainAlertState _state;
    private readonly TelegramSender _telegram;
    private readonly IConfiguration _configuration;
    private readonly IProcessSettingsStore _store;

    public OptionChainAlertsController(
        TradingDbContext db,
        ChainAlertState state,
        TelegramSender telegram,
        IConfiguration configuration,
        IProcessSettingsStore store)
    {
        _db = db;
        _state = state;
        _telegram = telegram;
        _configuration = configuration;
        _store = store;
    }

    /// <summary>The settings, and the alerts recorded on an IST day (today when omitted), newest first.</summary>
    [HttpGet]
    public async Task<ActionResult<ChainAlertsResponse>> Get([FromQuery] DateOnly? day, CancellationToken cancellationToken)
    {
        var session = day ?? IstTime.DateOf(DateTime.UtcNow);
        var from = IstTime.StartOfDayUtc(session);
        var to = IstTime.StartOfDayUtc(session.AddDays(1));
        var rows = await _db.AlertEvents.AsNoTracking()
            .Where(e => e.Source == ChainAlertScanner.Source && e.OccurredUtc >= from && e.OccurredUtc < to)
            .OrderByDescending(e => e.OccurredUtc).ThenByDescending(e => e.Id)
            .Take(500)
            .ToListAsync(cancellationToken);

        var (settings, problem) = await ChainAlertService.ReadSettingsAsync(_db, cancellationToken);
        var snapshot = _state.Snapshot;
        var channel = ChainAlertService.MarketChannel(_configuration, out _);

        return Ok(new ChainAlertsResponse(
            settings,
            problem,
            User.IsInRole(UserRoles.Admin),
            snapshot.Enabled,
            snapshot.LastScanUtc,
            snapshot.LastError,
            snapshot.LastErrorUtc,
            _telegram.IsConfigured,
            AlertChannel.Name(channel),
            ChainAlertService.MaxMessages,
            (int)ChainAlertService.MessageWindow.TotalMinutes,
            snapshot.TelegramSent,
            snapshot.TelegramSuppressed,
            snapshot.LastTelegramProblem,
            rows.Select(ToDto).ToList()));
    }

    /// <summary>Replaces the settings; out-of-range thresholds are brought into range, and the stored value is returned.</summary>
    [HttpPut("settings")]
    [Authorize(Policy = AuthorizationPolicies.AdminOnly)]
    public async Task<ActionResult<ChainAlertSettings>> PutSettings([FromBody] ChainAlertSettings settings, CancellationToken cancellationToken)
    {
        if (settings is null) return BadRequest(new { message = "settings are required." });
        var stored = settings.Normalised();
        string by = User.GetUserName() ?? User.Identity?.Name ?? "admin";
        await _store.SetAsync(ChainAlertSettings.Key, stored.ToJson(), by, cancellationToken);
        return Ok(stored);
    }

    private static ChainAlertEventDto ToDto(Domain.Entities.AlertEvent e)
    {
        JsonElement? detail = null;
        string kind = string.Empty;
        if (!string.IsNullOrWhiteSpace(e.MetadataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(e.MetadataJson);
                detail = doc.RootElement.Clone();
                if (detail.Value.ValueKind == JsonValueKind.Object && detail.Value.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String)
                    kind = k.GetString() ?? string.Empty;
            }
            catch (JsonException)
            {
                // A row written by hand; listed without its detail.
            }
        }

        return new ChainAlertEventDto(e.Id, e.OccurredUtc, e.Underlying, kind, e.Severity, e.Title, e.Message, e.DeliveredToTelegram, detail);
    }
}
