using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>Runs physical expiry for the configured artifact store.</summary>
internal sealed class ReviewArtifactSweeper(IReviewArtifactStore store, IOptions<ReviewArtifactSettings> settings,
    TimeProvider time, ILogger<ReviewArtifactSweeper> logger, BackgroundCosts? costs = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!store.Enabled || !settings.Value.SweepEnabled)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), time);
        do
        {
            try
            {
                using var passCost = costs?.Start(nameof(ReviewArtifactSweeper));
                await store.DeleteOlderThanAsync(time.GetUtcNow().AddDays(-settings.Value.EffectiveRetentionDays), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Review artifact expiry failed: {ErrorType}", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
