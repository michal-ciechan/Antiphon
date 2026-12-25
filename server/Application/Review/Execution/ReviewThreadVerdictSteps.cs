using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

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

    public static async Task<NodeResult> ThreadVerdictsAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!walk.Policy.AutoThreadVerdicts)
            return NodeResult.Skip(AutoOff);
        var current = walk.Iteration.Iteration;
        if (!walk.Run.Iterations.Any(i => i.Iteration < current && i.HeadSha != null))
            return NodeResult.Skip(FirstIteration);
        if (walk.Run.DryRun)
            return NodeResult.Skip(DryRun);

        // Open threads, and outdated ones (D-6: an outdated thread gets its reply on a verdict pass, never from the sync path).
        var statuses = ReviewRoundsPolicy.OpenStatuses.Append(ReviewFindingStatus.Outdated).ToList();
        var findings = await walk.Store.TrackedOpenFindingsWithEventsAsync(walk.Key, statuses, ct);
        var disputed = ReviewDisputes.DisputedInputs(findings);
        var head = walk.Iteration.HeadSha ?? walk.HeadSha;
        var policy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        var verdicts = await ReviewThreadVerdicts.ApplyAsync(findings, head, policy, walk.Services.GetService<DecisionChain>(), ReadAsync, walk.Now(),
            walk.Store.AddFindingEvent, ct, token => walk.Host.ListApprovalsAsync(walk.Binding.Target, token));
        await ReviewDisputes.ReconcileCheckedAsync(walk, disputed, ct);
        return NodeResult.Ok(null, Describe(verdicts), verdicts);

        async Task<string?> ReadAsync(string path)
        {
            if (!walk.Host.Capabilities.CanReadFiles)
                throw new CodeHostException(CodeHostFailureKind.Unsupported, "The code host reads no files.");
            return await walk.Host.ReadFileAsync(walk.Binding.Target, head, path, ct);
        }
    }

    /// <summary>The node summary: the count of each verdict, or that there was no thread to judge.</summary>
    public static string Describe(IReadOnlyList<ReviewFinishVerdict> verdicts) =>
        verdicts.Count == 0
            ? "No open thread from another reviewer to judge."
            : "Other reviewers' threads: " + string.Join(", ", verdicts.GroupBy(v => v.Verdict, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}"));
}
