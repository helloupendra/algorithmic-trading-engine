// src/AlgoTrading.Api/Services/Lab/LabStartupReconciler.cs
namespace AlgoTrading.Api.Services.Lab;

/// <summary>
/// The lab registry is in memory, so after an API restart a run may still read Pending or Running with nothing
/// behind it. At startup each such run whose runner is gone (a queued run never had one) is Failed with
/// <see cref="LabRunControl.RestartReason"/>. Simpler than the backtest's adoption: a lab run is minutes long and
/// is started again with one click.
/// </summary>
public sealed class LabStartupReconciler : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<LabStartupReconciler> _logger;

    public LabStartupReconciler(IServiceScopeFactory scopeFactory, ILogger<LabStartupReconciler> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var control = scope.ServiceProvider.GetRequiredService<LabRunControl>();
            var result = await control.ReconcileAtStartupAsync(LabRunControl.RestartReason, cancellationToken);
            if (result.Failed > 0)
                _logger.LogWarning("Closed {Count} lab run(s) a previous API process left open.", result.Failed);
            if (result.LeftOpen > 0)
                _logger.LogWarning("Left {Count} lab run(s) Running: their runners outlived the restart and report by themselves.", result.LeftOpen);
        }
        catch (Exception ex)
        {
            // Never block startup on this: an open run can still be stopped from its page.
            _logger.LogError(ex, "Could not reconcile lab runs at startup.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
