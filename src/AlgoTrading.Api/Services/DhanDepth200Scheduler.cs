using System.Globalization;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services;

/// <summary>
/// Starts the 200-level depth recorder, <c>python -m market_data.live.dhan_depth</c>,
/// for each leg of an NSE trading day's plan (<see cref="DhanDepth200Schedule"/>),
/// when <c>Dhan:Depth200:Enabled</c> is on: two minutes before the open to two
/// after the derivatives close, on the underlying's near-month future.
/// </summary>
/// <remarks>
/// <para>
/// A separate process, as for the closing auction (<see cref="DhanCasScheduler"/>):
/// its socket is not the live feed's, and a fault in it can cost the day's depth
/// but nothing that trades. One process at a time: the next leg starts only after
/// the last one's process has exited, and the recorder's file lock holds even
/// against an orphan from an API that died hard.
/// </para>
/// <para>
/// A leg whose process fails is started again after 1, 2, 4, 8 and 16 minutes,
/// at most <see cref="DhanDepth200Schedule.MaxStartsPerLeg"/> times. Dhan refusing
/// it (805, 806, a dead token) stops the day. A day that loses depth that way,
/// or has no contract to record, is said once to the System channel.
/// </para>
/// <para>
/// The setting is read on every check: turning it on needs no restart, and
/// turning it off stops a running recorder within <see cref="CheckInterval"/>.
/// </para>
/// </remarks>
public sealed class DhanDepth200Scheduler : BackgroundService
{
    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(30);

    /// <summary>How often the plan and the switch are looked at.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);

    /// <summary>A plan with no contract (the morning import not run yet) is looked for again this often.</summary>
    private static readonly TimeSpan EmptyPlanRetry = TimeSpan.FromMinutes(5);

    /// <summary>The process is given this long past its leg's end to store its last rows before it is stopped.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketSessionService _sessions;
    private readonly ForecastJobRunner _runner;
    private readonly DhanDepth200State _state;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly ILogger<DhanDepth200Scheduler> _logger;
    private bool? _saidEnabled;
    private (DateOnly Day, string Underlying, DateTime BuiltUtc, DhanDepth200Plan? Plan)? _plan;

    public DhanDepth200Scheduler(
        IServiceScopeFactory scopes,
        IMarketSessionService sessions,
        ForecastJobRunner runner,
        DhanDepth200State state,
        IOptionsMonitor<DhanSettings> settings,
        ILogger<DhanDepth200Scheduler> logger)
    {
        _scopes = scopes;
        _sessions = sessions;
        _runner = runner;
        _state = state;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>A day's plan from the session service and the contracts. The status endpoint shows the same.</summary>
    public static async Task<DhanDepth200Plan?> PlanForAsync(
        IMarketSessionService sessions, DhanDepth200Contracts contracts, string underlying, DateOnly day, CancellationToken cancellationToken)
    {
        var fo = sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
        if (!fo.IsTradingDay) return null;
        var cm = sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "CM");
        var futures = await contracts.FuturesAsync(underlying, day, cancellationToken);
        return DhanDepth200Schedule.PlanOn(day, fo.IsTradingDay, fo.SessionOpenUtc, fo.SessionCloseUtc, cm.SessionCloseUtc, futures);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(FirstLook, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DhanDepth200Scheduler tick failed.");
            }

            try { await Task.Delay(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var settings = _settings.CurrentValue.Depth200;
        if (_saidEnabled != settings.Enabled)
        {
            _logger.LogInformation(settings.Enabled
                ? "Dhan 200-level depth recorder is on: the {Underlying} near-month future, from 2 min before the open to 2 min after the derivatives close on NSE trading days."
                : "Dhan 200-level depth recorder is off (Dhan:Depth200:Enabled=false).", settings.Underlying);
            _saidEnabled = settings.Enabled;
        }

        if (!settings.Enabled) return;

        var now = DateTime.UtcNow;
        var day = IstTime.DateOf(now);
        var plan = await PlanAsync(day, settings.Underlying, now, ct);
        if (plan is null || _state.StoppedBecause(day) is not null) return;

        if (plan.Legs.Count == 0)
        {
            // Said once, and only once the window has begun: before the open the
            // morning's import may still be on its way.
            var fo = _sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "FO");
            if (now >= fo.SessionOpenUtc - DhanDepth200Schedule.ConnectBeforeOpen && now < fo.SessionCloseUtc && _state.FirstTime(day, "no-contract"))
                await NotifyAsync(day, $"nothing could be recorded: {string.Join(" ", plan.Warnings)}", NotificationSeverity.Warning, ct);
            return;
        }

        var leg = DhanDepth200Schedule.LegAt(now, plan);
        if (leg is null || !DhanDepth200Schedule.Due(now, leg, _state.Leg(day, leg.Contract.SecurityId), stoppedToday: false)) return;

        await RunLegAsync(day, leg, settings, ct);
    }

    /// <summary>The day's plan, built once a day (and again every few minutes while it has no contract).</summary>
    private async Task<DhanDepth200Plan?> PlanAsync(DateOnly day, string underlying, DateTime now, CancellationToken ct)
    {
        if (_plan is { } cached && cached.Day == day && string.Equals(cached.Underlying, underlying, StringComparison.OrdinalIgnoreCase)
            && (cached.Plan is not { Legs.Count: 0 } || now - cached.BuiltUtc < EmptyPlanRetry))
        {
            return cached.Plan;
        }

        await using var scope = _scopes.CreateAsyncScope();
        var contracts = scope.ServiceProvider.GetRequiredService<DhanDepth200Contracts>();
        var plan = await PlanForAsync(_sessions, contracts, underlying, day, ct);
        _plan = (day, underlying, now, plan);
        if (plan is { Legs.Count: > 0 })
        {
            _logger.LogInformation("Dhan 200-level depth plan for {Session}: {Legs}{Warnings}", day,
                string.Join("; ", plan.Legs.Select(l => string.Create(CultureInfo.InvariantCulture,
                    $"{l.Contract.Symbol} ({l.Contract.Segment} {l.Contract.SecurityId}) {IstTime.ToIst(l.FromUtc):HH:mm}–{IstTime.ToIst(l.UntilUtc):HH:mm} IST"))),
                plan.Warnings.Count > 0 ? ". " + string.Join(" ", plan.Warnings) : string.Empty);
        }
        return plan;
    }

    private async Task RunLegAsync(DateOnly day, DhanDepth200Leg leg, DhanDepth200Settings settings, CancellationToken ct)
    {
        var securityId = leg.Contract.SecurityId;
        var now = DateTime.UtcNow;
        _state.Started(day, securityId, now);
        var record = _state.Leg(day, securityId);
        _logger.LogInformation("Dhan 200-level depth recorder starting for {Session}: {Symbol} until {Until:HH:mm} IST (start {Start} of {Max} for this contract).",
            day, leg.Contract.Symbol, IstTime.ToIst(leg.UntilUtc), record.Starts, DhanDepth200Schedule.MaxStartsPerLeg);

        // Stopped early if the switch goes off; the API stopping stops it too.
        using var off = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = WatchSwitchAsync(off);

        ForecastRunResult result;
        try
        {
            result = await _runner.RunModuleAsync("dhan-depth200", DhanDepth200Command.Arguments(day, leg, settings),
                leg.UntilUtc - now + Grace, off.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not a stop for the day: switched on again, it starts again.
            _state.Ended(day, securityId, DateTime.UtcNow, DhanDepth200Exit.Failed, "stopped: switched off (Dhan:Depth200:Enabled=false)");
            _logger.LogInformation("Dhan 200-level depth recorder stopped: switched off.");
            return;
        }
        catch
        {
            _state.Ended(day, securityId, DateTime.UtcNow, DhanDepth200Exit.Failed, "stopped: the API was shutting down");
            throw;
        }
        finally
        {
            await off.CancelAsync();
            await watch;
        }

        var exit = DhanDepth200Schedule.ReadExit(result.ExitCode);
        string outcome = Describe(exit, result);
        _state.Ended(day, securityId, DateTime.UtcNow, exit, outcome);

        switch (exit)
        {
            case DhanDepth200Exit.Recorded:
                _logger.LogInformation("Dhan 200-level depth recorder done for {Session} on {Symbol}: {Outcome}", day, leg.Contract.Symbol, outcome);
                return;
            case DhanDepth200Exit.NothingStreamed:
                _logger.LogWarning("Dhan 200-level depth recorder got nothing for {Session} on {Symbol}: {Outcome}", day, leg.Contract.Symbol, outcome);
                if (_state.FirstTime(day, "nothing-" + securityId))
                    await NotifyAsync(day, $"Dhan sent no depth for {leg.Contract.Symbol}: {outcome}", NotificationSeverity.Warning, ct);
                return;
            case DhanDepth200Exit.Refused:
                _logger.LogWarning("Dhan 200-level depth recorder refused for {Session}; nothing more today: {Outcome}", day, outcome);
                if (_state.FirstTime(day, "refused"))
                    await NotifyAsync(day, $"Dhan refused the recorder, so nothing more is recorded today: {outcome}", NotificationSeverity.Error, ct);
                return;
        }

        // Failed or Busy: started again once the pause since this start is over,
        // which is at once for a process that ran for a while.
        var after = _state.Leg(day, securityId);
        var pauseOver = now + DhanDepth200Schedule.RetryAfter(after.Starts);
        var again = pauseOver > DateTime.UtcNow ? pauseOver : DateTime.UtcNow;
        if (DhanDepth200Schedule.Due(again, leg, after, stoppedToday: false))
        {
            _logger.LogWarning("Dhan 200-level depth recorder ended early for {Session} on {Symbol} ({Outcome}); it is started again from {Again:HH:mm:ss} IST.",
                day, leg.Contract.Symbol, outcome, IstTime.ToIst(again));
            return;
        }

        // Busy means another recorder held the lock: one an API that died left
        // running, which records the leg itself. Nothing is lost to say.
        if (exit != DhanDepth200Exit.Busy && _state.FirstTime(day, "gave-up-" + securityId))
        {
            await NotifyAsync(day, $"the recorder for {leg.Contract.Symbol} stopped early {after.Starts} time(s) and is not started again before {IstTime.ToIst(leg.UntilUtc):HH:mm} IST: {outcome}",
                NotificationSeverity.Error, ct);
        }
    }

    /// <summary>Cancels <paramref name="off"/> once the switch is turned off; ends when <paramref name="off"/> is cancelled for any reason.</summary>
    private async Task WatchSwitchAsync(CancellationTokenSource off)
    {
        try
        {
            while (!off.IsCancellationRequested)
            {
                await Task.Delay(CheckInterval, off.Token);
                if (!_settings.CurrentValue.Depth200.Enabled)
                {
                    _logger.LogInformation("Dhan:Depth200:Enabled was turned off; stopping the depth recorder.");
                    await off.CancelAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The recorder ended, or the API is stopping.
        }
    }

    /// <summary>The outcome in a line, for the log, the status endpoint and the System message.</summary>
    public static string Describe(DhanDepth200Exit exit, ForecastRunResult result)
    {
        string what = exit switch
        {
            DhanDepth200Exit.Recorded => "recorded",
            DhanDepth200Exit.NothingStreamed => "Dhan sent no depth packet in the whole window",
            DhanDepth200Exit.Refused => "Dhan refused the recorder (805 too many sockets, 806 no data plan, or the token)",
            DhanDepth200Exit.Busy => "another depth recorder was still running",
            _ => $"the recorder {result.Failure ?? "failed"}",
        };
        return result.LastLine is { Length: > 0 } line ? $"{what}. Last line: {line}" : what + ".";
    }

    private async Task NotifyAsync(DateOnly day, string text, NotificationSeverity severity, CancellationToken ct)
    {
        _logger.LogWarning("Dhan 200-level depth for {Session}: {Text}", day, text);
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetRequiredService<ISystemNotifier>();
            await notifier.NotifyAsync(
                NotificationCategory.System,
                severity,
                "Depth not recorded",
                $"Dhan 200-level depth, {day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: {text} Status: GET /api/Dhan/depth200.",
                cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not send the depth recorder's notice.");
        }
    }
}
