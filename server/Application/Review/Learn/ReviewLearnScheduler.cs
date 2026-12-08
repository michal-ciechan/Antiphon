using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>GitHub #205: what one scheduled tick did: the learn pass, and how many proposals the A/B gate moved on (0 with the gate off).</summary>
public sealed record ReviewLearnTick(ReviewLearnRunDto Learned, int Advanced);

/// <summary>
/// GitHub #191: the scheduled learn pass. Every <c>Review:Learn:IntervalMinutes</c> (0, the default: only on request) with
/// <c>Review:Layers</c> configured, it runs <see cref="ReviewLearnService.LearnAsync"/> over every repo's new signals; GitHub #192: then,
/// with <c>Review:Learn:Eval:Enabled</c>, <see cref="ReviewLearnEvalService.AdvanceAllAsync"/> (start and decide the A/Bs).
/// GitHub #205: a tick has no request, so it runs as the system actor <see cref="Actor"/> (<see cref="ReviewSystemViewer"/>): instance-wide
/// read scope, and <c>scheduler</c> as the proposals' <c>RequestedBy</c> and the A/B runs' actor.
/// </summary>
public sealed class ReviewLearnScheduler(
    IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewLearnScheduler> logger) : BackgroundService
{
    /// <summary>GitHub #205: the identity a scheduled pass acts as.</summary>
    public const string Actor = "scheduler";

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
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Review learn pass failed; the next pass tries again");
            }

            await Task.Delay(TimeSpan.FromMinutes(minutes), time, stoppingToken);
        }
    }

    /// <summary>
    /// One scheduled tick, outside any request: the learn pass over every repo, then (with <c>Review:Learn:Eval:Enabled</c>) the A/B gate,
    /// in one scope acting as <see cref="Actor"/>. What fails is thrown; the loop logs it and tries again on the next tick.
    /// </summary>
    public async Task<ReviewLearnTick> TickAsync(CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
        var result = await scope.ServiceProvider.GetRequiredService<ReviewLearnService>().LearnAsync(ReviewLearnService.Scheduled, null, null, ct);
        if (result.Proposals.Count > 0)
            logger.LogInformation("Review learn pass {LearnRunId}: {Groups} signal groups, {Proposals} proposals, {PullRequests} pull requests",
                result.LearnRunId, result.Groups, result.Proposals.Count, result.PullRequests.Count(p => p.Number is not null));
        // GitHub #192: then the A/B eval gate starts the new proposals' A/Bs and decides the finished ones.
        var advanced = settings.Value.Learn?.Eval is { Enabled: true }
            ? await scope.ServiceProvider.GetRequiredService<ReviewLearnEvalService>().AdvanceAllAsync(ct)
            : 0;
        if (advanced > 0)
            logger.LogInformation("Review learn A/B gate: {Advanced} proposals changed state", advanced);
        return new ReviewLearnTick(result, advanced);
    }
}
