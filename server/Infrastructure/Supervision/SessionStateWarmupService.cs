using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Infrastructure.Supervision;

/// <summary>
/// Pins and evicts session state off the host start path. <see cref="StartAsync"/> returns while the
/// first pass is still running, so the web host can listen; a reader loads a cold session itself.
/// </summary>
public sealed class SessionStateWarmupService(SessionStateStore states, ILogger<SessionStateWarmupService> logger, BackgroundCosts? costs = null) : BackgroundService
{
    private readonly TaskCompletionSource _firstPass = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the first warm attempt finishes, successfully or not. Start does not wait.</summary>
    internal Task FirstPass => _firstPass.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { using var passCost = costs?.Start(nameof(SessionStateWarmupService)); await states.WarmAsync(stoppingToken); }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Session state warmup failed; readers load on first use");
        }
        finally { _firstPass.TrySetResult(); }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { using var passCost = costs?.Start(nameof(SessionStateWarmupService)); await states.WarmAsync(stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Session state pin maintenance failed; retaining previous pins");
            }
        }
    }
}
