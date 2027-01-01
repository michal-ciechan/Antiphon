using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>Reconciles durable review task bindings with retained runner snapshots.</summary>
internal sealed class ReviewTaskTranscriptService(IServiceScopeFactory scopes, IReviewArtifactStore artifacts,
    IOptions<ReviewArtifactSettings> retention, IOptions<ReviewKafkaEventSettings> events,
    TimeProvider time, ILogger<ReviewTaskTranscriptService> logger) : BackgroundService
{
    private const int BatchSize = 20;
    private Guid? _after;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!artifacts.Enabled || retention.Value.ExcludePullRequestText) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3), time);
        try
        {
            do { _after = await SweepAsync(_after, stoppingToken); }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // The runner's detached children can survive the server. Save their latest evidence
            // without assigning terminal status to a task that is still running.
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                Guid? cursor = null;
                do { cursor = await SweepAsync(cursor, budget.Token, activeOnly: true); }
                while (cursor is not null);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
        }
    }

    private async Task<Guid?> SweepAsync(Guid? after, CancellationToken ct, bool activeOnly = false)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(ReviewTaskTranscriptService));
            var work = scope.ServiceProvider.GetRequiredService<IReviewTaskTranscriptWorkStore>();
            var runner = scope.ServiceProvider.GetRequiredService<ISessionRunnerClient>();
            var capture = new ReviewNativeTranscriptCapture(artifacts, runner, time);
            var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-retention.Value.EffectiveRetentionDays);
            var tasks = await work.ReadAsync(after, BatchSize, cutoff, activeOnly, ct);
            foreach (var task in tasks)
            {
                try
                {
                    foreach (var sessionId in task.SessionIds)
                    {
                        var ranges = await runner.GetTaskTranscriptRangesAsync(sessionId, task.TaskId, ct);
                        foreach (var range in ranges)
                        {
                            var terminal = task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled;
                            if (range.TaskId != task.TaskId
                                || !await capture.SaveAsync(task.Location, task.Attempt, sessionId, range, terminal, ct)
                                || !events.Value.Enabled)
                                continue;
                            var part = ReviewArtifactParts.TranscriptRange(range.RangeId!.Value);
                            await work.NotifyPartialAsync(task, part, ct);
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug("Review transcript capture for {TaskId} will retry ({ErrorType})", task.TaskId, ex.GetType().Name);
                }
            }
            return tasks.Count == BatchSize ? tasks[^1].TaskId : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Review transcript sweep failed ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }
}
