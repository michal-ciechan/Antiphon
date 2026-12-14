using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// CARD-2154 (D-5): the <c>thread-verdicts</c> node. On a reviewed push after the first, with
/// <c>Review:Policy:AutoThreadVerdicts</c> on and the run not a dry run, it judges each open thread another reviewer opened
/// (<see cref="ReviewThreadVerdicts"/>) in one batched decision. Otherwise it skips with no decision call. Reconcile judges
/// those threads whatever this node does.
/// </summary>
public static class ReviewThreadVerdictSteps
{
    public const string Step = "ThreadVerdicts";

    public const string AutoOff =
        "Other reviewers' threads are not judged on a push (Review:Policy:AutoThreadVerdicts is off). Reconcile still judges them.";

    public const string FirstIteration = "The first iteration: other reviewers' threads are judged on a later push, or by reconcile.";

    public const string DryRun = "A dry run does not judge other reviewers' threads.";

    public static Task<NodeResult> ThreadVerdictsAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!walk.Policy.AutoThreadVerdicts)
            return Task.FromResult(NodeResult.Skip(AutoOff));
        var current = walk.Iteration.Iteration;
        if (!walk.Run.Iterations.Any(i => i.Iteration < current && i.HeadSha != null))
            return Task.FromResult(NodeResult.Skip(FirstIteration));
        if (walk.Run.DryRun)
            return Task.FromResult(NodeResult.Skip(DryRun));

        // S3 stub: the judging pass arrives in S4; until then the node skips without a decision call.
        return Task.FromResult(NodeResult.Skip(
            "Other reviewers' threads are not judged on a push yet (CARD-2154 S4 adds it). Reconcile still judges them."));
    }
}
