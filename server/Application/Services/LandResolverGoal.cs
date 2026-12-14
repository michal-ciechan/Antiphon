namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2448 D-3: what a land-spawned Merge child is told to publish. The land service picks it from the
/// refusal reason; <see cref="AgentTaskService.CreateMergeTaskAsync"/> only writes the goal text.
/// </summary>
public enum LandResolverGoal
{
    /// <summary>Linear <c>rebase_conflict</c>: start at the reviewed SHA, rebase onto the target, and
    /// force-with-lease push the owner branch only.</summary>
    RebaseOntoTarget = 0,

    /// <summary><c>merge_branch_needs_merge_role</c>: start at the target tip, <c>git merge</c> the reviewed
    /// SHA, and fast-forward the target (docs/release-gates.md, Merge role).</summary>
    MergeReviewedTip = 1,
}
