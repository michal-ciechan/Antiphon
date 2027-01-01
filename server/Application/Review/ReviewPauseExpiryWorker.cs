using Antiphon.Server.Application.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #297: a pause set with an auto-resume time ends by itself. Every minute this pass resumes the pauses whose time has come
/// (<see cref="ReviewPoller.ResumeExpiredPausesAsync"/>), so automatic rounds come back within a minute of the time the person chose.
/// </summary>
public sealed class ReviewPauseExpiryWorker(ReviewPoller poller, TimeProvider time, ILogger<ReviewPauseExpiryWorker> logger, BackgroundCosts? costs = null) : BackgroundService
{
    /// <summary>How often the pass looks for pauses whose auto-resume time has come.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var passCost = costs?.Start(nameof(ReviewPauseExpiryWorker));
                await poller.ResumeExpiredPausesAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The review pause auto-resume pass failed; the next minute retries.");
            }
        }
    }
}
