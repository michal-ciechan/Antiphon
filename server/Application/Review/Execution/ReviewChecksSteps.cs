using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// CARD-2512: the <c>await-checks</c> node, between the approval question and bot approval. It reads the head's status checks and the
/// base branch protection's required ones (or <c>RequiredChecks</c>) and routes <c>green</c> to bot approval, <c>pending</c> and
/// <c>failed</c> to a wait on the <c>checks</c> event, and <c>timed-out</c> (pending past <c>ChecksTimeoutMinutes</c>) to the same wait,
/// reported and not approved; a check that then finishes, or a push, still moves the run on.
/// A code-host check event refreshes the run, and the wait takes the <c>checks</c> event once the head's check state differs from what
/// this node last found (<see cref="Wake"/>), so no poll is needed.
/// </summary>
public static class ReviewChecksSteps
{
    public const string Step = "AwaitChecks";

    /// <summary>The wait event a changed check state delivers.</summary>
    public const string WaitEvent = "checks";

    public static async Task<NodeResult> AwaitChecksAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var policy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        var verdict = await ReadAsync(walk.Host, walk.Binding.Target, walk.Run.Subject.BaseRef, walk.HeadSha, policy, ct);
        if (verdict.Outcome == ReviewChecksGate.PendingOutcome
            && walk.Now() - PendingSince(walk.Run.Nodes, execution, walk.Now()) >= ReviewChecksGate.TimeoutOf(policy))
        {
            verdict = verdict with
            {
                Outcome = ReviewChecksGate.TimedOut,
                Summary = $"Checks still pending after {ReviewChecksGate.TimeoutOf(policy).TotalMinutes:0} minutes (ChecksTimeoutMinutes); "
                    + $"not approved. {verdict.Summary}",
            };
        }

        if (verdict.Read)
        {
            var failed = verdict.Failed.Select(c => c.Name).ToList();
            var pending = verdict.Pending.Select(c => c.Name).ToList();
            var (state, description) = verdict.Outcome switch
            {
                ReviewChecksGate.Failed => (CodeHostStatusState.Failure, $"Required check failed: {string.Join(", ", failed)}"),
                ReviewChecksGate.PendingOutcome => (CodeHostStatusState.Pending, $"Waiting on CI: {string.Join(", ", pending)}"),
                ReviewChecksGate.TimedOut => (CodeHostStatusState.Pending, $"Checks still pending, not approved: {string.Join(", ", pending)}"),
                _ => ((CodeHostStatusState?)null, ""),
            };
            if (state is { } posted)
                await walk.SetStatusAsync(ReviewWalk.ApprovalStatusContext, posted, description, ct);
        }

        return NodeResult.Ok(verdict.Outcome, verdict.Summary, verdict);
    }

    /// <summary>The head's checks judged under <paramref name="policy"/>; waiting off reads nothing.</summary>
    public static async Task<ReviewChecksVerdict> ReadAsync(ICodeHost host, CodeHostTarget target, string baseRef, string headSha,
        ReviewPolicySettings policy, CancellationToken ct)
    {
        var checks = ReviewChecksGate.ModeOf(policy) == ReviewChecksGate.Off ? null : await host.GetChecksAsync(target, baseRef, headSha, ct);
        return ReviewChecksGate.Evaluate(checks, policy);
    }

    /// <summary>
    /// When the checks have been pending: the start of the run of consecutive <c>pending</c> executions of this node in its iteration
    /// that ends at <paramref name="execution"/> (a failure that went back to pending starts the clock again).
    /// </summary>
    public static DateTime PendingSince(IEnumerable<ReviewNodeExecution> executions, ReviewNodeExecution execution, DateTime now)
    {
        var since = execution.StartedAt ?? now;
        foreach (var earlier in executions
                     .Where(n => n.NodeId == execution.NodeId && n.Iteration == execution.Iteration && n.ItemKey == null
                         && n.Sequence < execution.Sequence)
                     .OrderByDescending(n => n.Sequence))
        {
            if (earlier.Outcome != ReviewChecksGate.PendingOutcome)
                break;
            since = earlier.StartedAt ?? since;
        }

        return since;
    }

    /// <summary>
    /// Whether a wait on <see cref="WaitEvent"/> takes the event, and why: the head's check state (<paramref name="fresh"/>) differs from
    /// the verdict of the execution that routed into the wait (any settled state when there is none; pending is no change after a
    /// timed-out verdict), or the checks have been pending past the timeout. Null leaves the run parked.
    /// </summary>
    public static string? Wake(ReviewRun run, ReviewNodeExecution wait, ReviewChecksVerdict fresh, DateTime now, TimeSpan timeout)
    {
        var before = run.Nodes.Where(n => n.Iteration == wait.Iteration && n.ItemKey == null && n.Sequence < wait.Sequence)
            .OrderByDescending(n => n.Sequence).FirstOrDefault();
        var last = before is null ? null : ReviewWalk.Output<ReviewChecksVerdict>(before);
        if (last is null)
            return fresh.Outcome == ReviewChecksGate.PendingOutcome ? null : $"checks {fresh.Outcome}: {fresh.Summary}";
        // Still pending after a timeout is no change: the run stays parked until a check finishes or the author pushes.
        var stillPending = last.Outcome == ReviewChecksGate.TimedOut && fresh.Outcome == ReviewChecksGate.PendingOutcome;
        if (fresh.Outcome != last.Outcome && !stillPending)
            return $"checks {last.Outcome} -> {fresh.Outcome}: {fresh.Summary}";
        if (last.Outcome == ReviewChecksGate.PendingOutcome && now - PendingSince(run.Nodes, before!, now) >= timeout)
            return $"checks still pending past {timeout.TotalMinutes:0} minutes";
        return null;
    }
}
