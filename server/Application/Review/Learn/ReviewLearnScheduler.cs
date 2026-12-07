using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #191: the scheduled learn pass. Every <c>Review:Learn:IntervalMinutes</c> (0, the default: only on request) with
/// <c>Review:Layers</c> configured, it runs <see cref="ReviewLearnService.LearnAsync"/> over every repo's new signals; GitHub #192: then,
/// with <c>Review:Learn:Eval:Enabled</c>, <see cref="ReviewLearnEvalService.AdvanceAllAsync"/> (start and decide the A/Bs).
/// </summary>
public sealed class ReviewLearnScheduler(
    IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewLearnScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var minutes = settings.Value.Learn?.IntervalMinutes ?? 0;
            if (minutes <= 0 || !settings.Value.Layers.IsConfigured)
            {
                await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
                continue;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<ReviewLearnService>()
                    .LearnAsync(ReviewLearnService.Scheduled, null, null, stoppingToken);
                if (result.Proposals.Count > 0)
                    logger.LogInformation("Review learn pass {LearnRunId}: {Groups} signal groups, {Proposals} proposals, {PullRequests} pull requests",
                        result.LearnRunId, result.Groups, result.Proposals.Count, result.PullRequests.Count(p => p.Number is not null));
                // GitHub #192: then the A/B eval gate starts the new proposals' A/Bs and decides the finished ones.
                if (settings.Value.Learn?.Eval is { Enabled: true }
                    && await scope.ServiceProvider.GetRequiredService<ReviewLearnEvalService>().AdvanceAllAsync(stoppingToken) is > 0 and var advanced)
                    logger.LogInformation("Review learn A/B gate: {Advanced} proposals changed state", advanced);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Review learn pass failed; the next pass tries again");
            }

            await Task.Delay(TimeSpan.FromMinutes(minutes), time, stoppingToken);
        }
    }
}
