using System.Globalization;
using AlgoTrading.Application.Interfaces;
using AlgoTrading.Domain.Entities;
using AlgoTrading.Infrastructure.Providers.Dhan;
using AlgoTrading.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace AlgoTrading.Api.Services;

/// <summary>
/// Starts the closing-auction recorder, <c>python -m market_data.live.dhan_cas</c>,
/// at 15:28 IST on NSE trading days from 7 Dec 2026, when <c>Dhan:Cas:Enabled</c>
/// is on. The process opens its own Dhan socket, records until 15:42 and exits.
/// </summary>
/// <remarks>
/// <para>
/// A separate process, not a thread of the API or of the live feed: the feed's
/// socket is left exactly as it is, and a fault in the recorder can cost the
/// auction's record but nothing that trades. The API starts it because the API
/// knows the exchange calendar and the day's close (<see cref="DhanCasSchedule"/>),
/// the interpreter, and the engine directory, as for the forecasts.
/// </para>
/// <para>
/// One process at a time, at most <see cref="DhanCasSchedule.MaxStartsPerDay"/>
/// a day, 30 s apart, and none once Dhan has refused it. A day that ends without
/// a recording is said once to the System channel, with the process's last line.
/// If the API stops while the recorder runs, the recorder is stopped with it
/// (the runner kills the process tree), and the API that comes back starts a new
/// one while the window lasts.
/// </para>
/// <para>
/// The setting is read on every check, so turning it on in appsettings.Local.json
/// needs no restart.
/// </para>
/// </remarks>
public sealed class DhanCasScheduler : BackgroundService
{
    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);

    /// <summary>The process is given this long past the window's end to say goodbye before it is stopped.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    private readonly IServiceScopeFactory _scopes;
    private readonly IMarketSessionService _sessions;
    private readonly ForecastJobRunner _runner;
    private readonly DhanCasState _state;
    private readonly IOptionsMonitor<DhanSettings> _settings;
    private readonly ILogger<DhanCasScheduler> _logger;
    private bool? _saidEnabled;

    public DhanCasScheduler(
        IServiceScopeFactory scopes,
        IMarketSessionService sessions,
        ForecastJobRunner runner,
        DhanCasState state,
        IOptionsMonitor<DhanSettings> settings,
        ILogger<DhanCasScheduler> logger)
    {
        _scopes = scopes;
        _sessions = sessions;
        _runner = runner;
        _state = state;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Today's window, or null on a day without one. The status endpoint shows the same.</summary>
    public static DhanCasWindow? WindowFor(IMarketSessionService sessions, DateOnly day)
    {
        var info = sessions.GetSessionInfo(IstTime.MiddayUtc(day), "NSE", "CM");
        return DhanCasSchedule.WindowOn(day, info.IsTradingDay, info.SessionCloseUtc);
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
                _logger.LogError(ex, "DhanCasScheduler tick failed.");
            }

            try { await Task.Delay(CheckInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        bool enabled = _settings.CurrentValue.Cas.Enabled;
        if (_saidEnabled != enabled)
        {
            _logger.LogInformation(enabled
                ? "Dhan closing-auction recorder is on: it records from 2 min before to 12 min after the NSE cash close on trading days from {From}."
                : "Dhan closing-auction recorder is off (Dhan:Cas:Enabled=false).", EquityMarketHours.ClosingAuctionFrom);
            _saidEnabled = enabled;
        }

        if (!enabled) return;

        var now = DateTime.UtcNow;
        var window = WindowFor(_sessions, IstTime.DateOf(now));
        if (window is null || !DhanCasSchedule.Due(now, window, _state.Today(window.Session))) return;

        _state.Started(window.Session, now);
        var arguments = DhanCasCommand.Arguments(window);
        var timeout = window.DisconnectUtc - now + Grace;
        _logger.LogInformation("Dhan closing-auction recorder starting for {Session}, until {Until:HH:mm} IST (start {Start} of {Max}).",
            window.Session, IstTime.ToIst(window.DisconnectUtc), _state.Today(window.Session).Starts, DhanCasSchedule.MaxStartsPerDay);

        ForecastRunResult result;
        try
        {
            result = await _runner.RunModuleAsync("dhan-cas", arguments, timeout, ct);
        }
        catch
        {
            _state.Ended(window.Session, DateTime.UtcNow, DhanCasExit.Failed, "stopped: the API was shutting down");
            throw;
        }

        var exit = DhanCasSchedule.ReadExit(result.ExitCode);
        string outcome = Describe(exit, result);
        _state.Ended(window.Session, DateTime.UtcNow, exit, outcome);

        if (exit == DhanCasExit.Recorded)
        {
            _logger.LogInformation("Dhan closing-auction recorder done for {Session}: {Outcome}", window.Session, outcome);
            return;
        }

        var today = _state.Today(window.Session);
        bool another = exit == DhanCasExit.Failed && DhanCasSchedule.Due(DateTime.UtcNow + DhanCasSchedule.RetryAfter, window, today with { LastStartUtc = null });
        if (another)
        {
            _logger.LogWarning("Dhan closing-auction recorder ended early for {Session} ({Outcome}); it is started again in {Seconds} s.",
                window.Session, outcome, DhanCasSchedule.RetryAfter.TotalSeconds);
            return;
        }

        await NotifyAsync(window, exit, outcome, ct);
    }

    /// <summary>The outcome in a line, for the log, the status endpoint and the System message.</summary>
    public static string Describe(DhanCasExit exit, ForecastRunResult result)
    {
        string what = exit switch
        {
            DhanCasExit.Recorded => "recorded",
            DhanCasExit.NothingStreamed => "Dhan sent no auction packet in the whole window",
            DhanCasExit.Refused => "Dhan refused the recorder (token, data plan or socket limit), or another recorder was running",
            _ => $"the recorder {result.Failure ?? "failed"}",
        };
        return result.LastLine is { Length: > 0 } line ? $"{what}. Last line: {line}" : what + ".";
    }

    private async Task NotifyAsync(DhanCasWindow window, DhanCasExit exit, string outcome, CancellationToken ct)
    {
        _logger.LogWarning("Dhan closing auction not recorded for {Session}: {Outcome}", window.Session, outcome);
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetRequiredService<ISystemNotifier>();
            await notifier.NotifyAsync(
                NotificationCategory.System,
                exit == DhanCasExit.Failed ? NotificationSeverity.Error : NotificationSeverity.Warning,
                "Closing auction not recorded",
                $"The Dhan closing-auction recorder did not record {window.Session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: {outcome} "
                + "The next try is the next trading day at 15:28 IST. Status: GET /api/Dhan/cas.",
                cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not send the closing-auction notice.");
        }
    }
}
