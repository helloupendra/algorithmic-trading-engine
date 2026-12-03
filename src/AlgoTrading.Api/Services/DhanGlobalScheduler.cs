using System.Globalization;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services;

/// <summary>
/// Starts the US stocks recorder, <c>python -m market_data.live.dhan_global</c>, for
/// each US session (<see cref="DhanGlobalSchedule"/>) when <c>Dhan:Global:Enabled</c>
/// is on: five minutes before the New York open to ten after the close, which is
/// the Indian night.
/// </summary>
/// <remarks>
/// <para>
/// A separate process, as for the closing auction and the 200-level depth: its
/// socket is not the live feed's, and a fault in it can cost a night's US bars but
/// nothing that trades. One process at a time: the next start waits for the last
/// one to exit, and the recorder's file lock holds even against an orphan from an
/// API that died hard.
/// </para>
/// <para>
/// A night whose process fails is started again after 1, 2, 4, 8 and 16 minutes,
/// at most <see cref="DhanGlobalSchedule.MaxStartsPerNight"/> times. Dhan refusing it
/// (805, 806, a dead token) ends the night. A night that ends without bars is said
/// once to the System channel.
/// </para>
/// <para>
/// The setting is read on every check: turning it on needs no restart, and turning
/// it off stops a running recorder within <see cref="CheckInterval"/>.
/// </para>
/// </remarks>
public sealed class DhanGlobalScheduler : BackgroundService
{
    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(30);

    /// <summary>How often the window and the switch are looked at.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);

    /// <summary>The process is given this long past the window's end to store its last rows before it is stopped.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    private readonly IServiceScopeFactory _scopes;
    private readonly ForecastJobRunner _runner;
    private readonly DhanGlobalState _state;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly ILogger<DhanGlobalScheduler> _logger;
    private bool? _saidEnabled;

    public DhanGlobalScheduler(
        IServiceScopeFactory scopes,
        ForecastJobRunner runner,
        DhanGlobalState state,
        IOptionsMonitor<DhanSettings> settings,
        ILogger<DhanGlobalScheduler> logger)
    {
        _scopes = scopes;
        _runner = runner;
        _state = state;
        _settings = settings;
        _logger = logger;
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
                _logger.LogError(ex, "DhanGlobalScheduler tick failed.");
            }

            try { await Task.Delay(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        bool enabled = _settings.CurrentValue.Global.Enabled;
        if (_saidEnabled != enabled)
        {
            _logger.LogInformation(enabled
                ? "Dhan US stocks recorder is on: each US session from 5 min before the New York open to 10 min after the close, as minute bars."
                : "Dhan US stocks recorder is off (Dhan:Global:Enabled=false).");
            _saidEnabled = enabled;
        }

        if (!enabled) return;

        var now = DateTime.UtcNow;
        var window = DhanGlobalSchedule.WindowAt(now);
        if (window is null || !DhanGlobalSchedule.Due(now, window, _state.Night(window.Session.Date))) return;

        await RunAsync(window, ct);
    }

    private async Task RunAsync(DhanGlobalWindow window, CancellationToken ct)
    {
        var session = window.Session.Date;
        var now = DateTime.UtcNow;
        _state.Started(session, now);
        _logger.LogInformation("Dhan US stocks recorder starting for the US session of {Session}: regular session {Open:HH:mm}–{Close:HH:mm} IST{Early}, until {Until:HH:mm} IST (start {Start} of {Max}).",
            session, IstTime.ToIst(window.Session.OpenUtc), IstTime.ToIst(window.Session.CloseUtc),
            window.Session.EarlyClose ? " (an early close)" : string.Empty, IstTime.ToIst(window.DisconnectUtc),
            _state.Night(session).Starts, DhanGlobalSchedule.MaxStartsPerNight);

        // Stopped early if the switch goes off; the API stopping stops it too.
        using var off = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = WatchSwitchAsync(off);

        ForecastRunResult result;
        try
        {
            result = await _runner.RunModuleAsync("dhan-global", DhanGlobalCommand.Arguments(window),
                window.DisconnectUtc - now + Grace, off.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not a stop for the night: switched on again, it starts again.
            _state.Ended(session, DateTime.UtcNow, DhanGlobalExit.Failed, "stopped: switched off (Dhan:Global:Enabled=false)");
            _logger.LogInformation("Dhan US stocks recorder stopped: switched off.");
            return;
        }
        catch
        {
            _state.Ended(session, DateTime.UtcNow, DhanGlobalExit.Failed, "stopped: the API was shutting down");
            throw;
        }
        finally
        {
            await off.CancelAsync();
            await watch;
        }

        var exit = DhanGlobalSchedule.ReadExit(result.ExitCode);
        string outcome = Describe(exit, result);
        _state.Ended(session, DateTime.UtcNow, exit, outcome);

        switch (exit)
        {
            case DhanGlobalExit.Recorded:
                _logger.LogInformation("Dhan US stocks recorder done for {Session}: {Outcome}", session, outcome);
                return;
            case DhanGlobalExit.NothingStreamed:
                _logger.LogWarning("Dhan US stocks recorder got no trade for {Session}: {Outcome}", session, outcome);
                if (_state.FirstTime(session, "nothing"))
                    await NotifyAsync(session, $"Dhan sent no US trade in the session: {outcome}", NotificationSeverity.Warning, ct);
                return;
            case DhanGlobalExit.Refused:
            case DhanGlobalExit.NotAllowed:
                _logger.LogWarning("Dhan US stocks recorder stopped for {Session}; nothing more tonight: {Outcome}", session, outcome);
                if (_state.FirstTime(session, "refused"))
                    await NotifyAsync(session, $"nothing more is recorded tonight: {outcome}", NotificationSeverity.Error, ct);
                return;
        }

        // Failed or Busy: started again once the pause since this start is over.
        var night = _state.Night(session);
        var pauseOver = now + DhanGlobalSchedule.RetryAfter(night.Starts);
        var again = pauseOver > DateTime.UtcNow ? pauseOver : DateTime.UtcNow;
        if (DhanGlobalSchedule.Due(again, window, night))
        {
            _logger.LogWarning("Dhan US stocks recorder ended early for {Session} ({Outcome}); it is started again from {Again:HH:mm:ss} IST.",
                session, outcome, IstTime.ToIst(again));
            return;
        }

        // Busy means another recorder held the lock (one an API that died left running): it records the night itself.
        if (exit != DhanGlobalExit.Busy && _state.FirstTime(session, "gave-up"))
        {
            await NotifyAsync(session, $"the recorder stopped early {night.Starts} time(s) and is not started again before {IstTime.ToIst(window.DisconnectUtc):HH:mm} IST: {outcome}",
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
                if (!_settings.CurrentValue.Global.Enabled)
                {
                    _logger.LogInformation("Dhan:Global:Enabled was turned off; stopping the US stocks recorder.");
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
    public static string Describe(DhanGlobalExit exit, ForecastRunResult result)
    {
        string what = exit switch
        {
            DhanGlobalExit.Recorded => "recorded",
            DhanGlobalExit.NothingStreamed => "Dhan sent no trade in the US session (a closure the calendar did not know, or a silent feed)",
            DhanGlobalExit.Refused => "Dhan refused the recorder (805 too many sockets, 806 no data plan, or the token)",
            DhanGlobalExit.Busy => "another US stocks recorder was still running",
            DhanGlobalExit.NotAllowed => "the window touched the Indian day, so no socket was opened",
            _ => $"the recorder {result.Failure ?? "failed"}",
        };
        return result.LastLine is { Length: > 0 } line ? $"{what}. Last line: {line}" : what + ".";
    }

    private async Task NotifyAsync(DateOnly session, string text, NotificationSeverity severity, CancellationToken ct)
    {
        _logger.LogWarning("Dhan US stocks for {Session}: {Text}", session, text);
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetRequiredService<ISystemNotifier>();
            await notifier.NotifyAsync(
                NotificationCategory.System,
                severity,
                "US stocks not recorded",
                $"Dhan US stocks, the US session of {session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: {text} Status: GET /api/Dhan/global.",
                cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not send the US stocks recorder's notice.");
        }
    }
}
