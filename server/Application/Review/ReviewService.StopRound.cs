using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #373: stopping the current round while the review stays open.</summary>
public sealed partial class ReviewService
{
    public const string StopRoundAuditNode = "review-round-stop";

    private const string PublishStep = "Publish";

    /// <summary>
    /// Stops the round being reviewed: its reviewers are stopped (what they spent is kept), nothing is posted, and the run waits, as after a
    /// round, for a push or a requested round. The stopped round reviewed nothing, so the next one covers the same changes. Refused once the
    /// round is posting its findings: they would be on the pull request without the run knowing.
    /// </summary>
    public async Task<ReviewRunDetailDto> StopRoundAsync(Guid id, string? reason, CancellationToken ct)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (why?.Length > MaxCloseReasonLength)
            throw new ValidationException("reason", $"A reason is at most {MaxCloseReasonLength} characters.");
        if (!await store.RunVisibleAsync(Scope, id, ct))
            throw reads.RunNotFound(id);

        var now = Now();
        ReviewRun run;
        List<(Guid Execution, string Handle)> stopping;
        await using (var transaction = await unit.BeginAsync(ct, joinExisting: false))
        {
            await work.LockRunWriteAsync(id, ct);
            run = await store.FindRunAsync(Scope, id, ReviewRunGraph.Walk, tracked: true, ct) ?? throw reads.RunNotFound(id);
            if (run.Status is not (ReviewRunStatus.Queued or ReviewRunStatus.Running) || run.Iterations.Count == 0)
                throw new ConflictException($"Review run {id} is {run.Status}; no round is running.", "review_round_not_running");
            if (run.DryRun)
                throw new ConflictException("A dry run has one round. Close it instead.", "review_round_not_running");
            var current = run.Iterations.Max(i => i.Iteration);
            var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
            var publish = workflow.Nodes.Where(n => n.Run == PublishStep).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            if (run.Nodes.Any(n => n.Iteration == current && n.ItemKey == null && publish.Contains(n.NodeId)))
                throw new ConflictException($"Round {run.Round} is done and its findings are being posted, so it cannot be stopped.", "review_round_not_running");
            var wait = workflow.Nodes.FirstOrDefault(n => n.Kind == ReviewNodeKind.Wait && n.ListParam("on") is var on && on.Contains("push") && on.Contains("recheck"))
                ?? throw new ConflictException("This review's workflow has no step that waits for another round. Close the review instead.",
                    "review_round_not_running");

            var by = viewer.Login + ReviewViewer.Via(viewer.ByoaKeyId);
            var stopped = $"Round {run.Round} stopped by {by}" + (why is null ? "" : $": {why}");
            stopping = ReviewerHandles(await work.OpenReviewersAsync(id, null, ct));
            await work.RetireOpenNodesAsync(id, now, stopped, kafkaEvents?.Value.Enabled == true, ct);
            var sequence = await work.MaxNodeSequenceAsync(id, ct);
            work.AddNodeExecution(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(),
                RunId = id,
                NodeId = StopRoundAuditNode,
                Iteration = 0,
                Sequence = sequence + 1,
                Kind = ReviewNodeKind.Completion,
                Status = ReviewNodeStatus.Succeeded,
                Outcome = "stop",
                StartedAt = now,
                CompletedAt = now,
                Summary = stopped,
                OutputJson = JsonSerializer.Serialize(new { actor = by, reason = why, round = run.Round, iteration = current, stoppedAt = now }),
            });
            work.AddNodeExecution(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(),
                RunId = id,
                NodeId = wait.Id,
                Iteration = current,
                Sequence = sequence + 2,
                Kind = ReviewNodeKind.Wait,
                Status = ReviewNodeStatus.Waiting,
                StartedAt = now,
                Summary = stopped,
                OutputJson = ReviewWalk.ToJson(new WaitOutput(wait.ListParam("on")) { Stopped = new(run.Round, by, now, why) }),
            });
            run.Status = ReviewRunStatus.AwaitingFixes;
            run.Stage = ReviewStage.AwaitingFixes;
            run.WaitingOn = ReviewWaitingOn.Author;
            // The walk still running loses the run here: every save of it checks this claim under the same lock.
            run.ExecutorClaimId = Guid.NewGuid();
            run.UpdatedAt = now;
            await unit.SaveAsync(ct);
            await transaction.CommitAsync(ct);
        }

        await PublishAsync(id, ct);
        await reviewTasks.ReconcileSupersededAsync(id, ct);
        await StopReviewersAsync(id, stopping, ct);
        await SetPendingAsync(run, ReviewWalk.ReviewStatusContext, $"Round {run.Round} stopped by {viewer.Login}", ct);
        return await GetRunAsync(id, ct);
    }

    /// <summary>The stopped round a run waits after, or null: a push or a requested round ends the wait and with it this note.</summary>
    private static ReviewStoppedRoundDto? StoppedRound(ReviewRun run) =>
        run.Nodes.Where(n => n.Kind == ReviewNodeKind.Wait && n.Status == ReviewNodeStatus.Waiting).MaxBy(n => n.Sequence) is { } wait
            ? ReviewWalk.Output<WaitOutput>(wait)?.Stopped
            : null;

    /// <summary>How long a round usually takes in the run's repository, asked only while a round runs.</summary>
    private async Task<int?> UsualRoundSecondsAsync(ReviewRun run, CancellationToken ct)
    {
        if (run.Status != ReviewRunStatus.Running)
            return null;
        var seconds = await work.RecentRoundSecondsAsync(run.Id, run.Subject.Host, run.Subject.Repo, ct);
        return seconds.Count == 0 ? null : (int)Math.Round(seconds.Order().ElementAt(seconds.Count / 2));
    }
}
