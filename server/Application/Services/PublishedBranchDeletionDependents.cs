using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>CARD-0824 S2. The open task (and the term) that still depends on a landed branch.</summary>
public sealed record BranchDependent(Guid TaskId, string Term);

/// <summary>
/// CARD-0824 S2 (V-17, Q-2). The first open dependent of a landed branch, or null. Each term is its own query so a
/// dropped term is visible; an open dependent defers the deletion, which is re-evaluated every sweep.
/// CARD-1729 Phase 9: each term is one <see cref="IPublishedBranchDeletionDependentsStore"/> read, asked in the same order.
/// </summary>
public static class PublishedBranchDeletionDependents
{
    /// <summary>
    /// Every spelling a task row may store for the landed branch: short, full or as its tracking name. The dependent
    /// terms and the runner lookup (Review 370083f1 A-1) both match on this one list.
    /// </summary>
    public static string[] BranchNames(string sourceFullRef)
    {
        var branch = sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? sourceFullRef[11..] : sourceFullRef;
        return [branch, "refs/heads/" + branch, "origin/" + branch, "refs/remotes/origin/" + branch];
    }

    /// <summary>The terms about open tasks alone. CARD-2829 asks them for a branch that was never landed.</summary>
    public static async Task<BranchDependent?> FindOpenAsync(
        IPublishedBranchDeletionDependentsStore store, Guid owner, string sourceFullRef, CancellationToken ct)
    {
        var names = BranchNames(sourceFullRef);
        var hit = await store.FindOpenOwnerAsync(owner, ct);
        if (hit is { } reopened) return new(reopened, "owner_open");
        hit = await store.FindOpenOnBaseBranchAsync(owner, names, ct);
        if (hit is { } baseBranch) return new(baseBranch, "worktree_base_branch");
        hit = await store.FindOpenOnBaseTaskAsync(owner, ct);
        if (hit is { } baseTask) return new(baseTask, "worktree_base_task");
        hit = await store.FindOpenRequestingBaseTaskAsync(owner, ct);
        if (hit is { } requested) return new(requested, "requested_worktree_base_task");
        // CARD-0753: an open repair against this owner may still need the owner's branch.
        hit = await store.FindOpenRepairAsync(owner, ct);
        if (hit is { } repair) return new(repair, "repair_source_open");
        hit = await store.FindOpenOnSameBranchAsync(owner, names, ct);
        if (hit is { } sameBranch) return new(sameBranch, "same_branch_open");
        return NamedBy(await store.ListOpenLinksAsync(owner, ct), owner, names[0]);
    }

    /// <summary>
    /// CARD-2845: an open task that merges into the branch, starts from it in any spelling git resolves, or follows or
    /// reviews its owner. A parent alone is no term: a child that uses the branch names it. The lowest id is reported,
    /// so the recorded detail stays the same from sweep to sweep.
    /// </summary>
    private static BranchDependent? NamedBy(List<OpenTaskBranchLinks> open, Guid owner, string branch)
    {
        BranchDependent? First(string term, Func<OpenTaskBranchLinks, bool> holds) =>
            open.Where(holds).MinBy(t => t.Id) is { } task ? new(task.Id, term) : null;
        bool Names(string? value) => DesktopLegacyReleasePolicyService.NamesBranch(value, branch);

        return First("merge_target_open", t => Names(t.MergeTargetRef))
            ?? First("worktree_base_ref_open", t => Names(t.WorktreeBaseRequestedRef) || Names(t.WorktreeBaseRef) || Names(t.WorktreeBaseBranch))
            ?? First("follow_up_open", t => t.FollowUpOfTaskId == owner)
            ?? First("review_open", t => t.ReviewSubjectTaskId == owner || t.VerificationSubjectTaskId == owner);
    }

    public static async Task<BranchDependent?> FindAsync(
        IPublishedBranchDeletionDependentsStore store, AgentTaskLanding op, CancellationToken ct)
    {
        var names = BranchNames(op.SourceFullRef);
        var owner = op.TaskId;

        if (await FindOpenAsync(store, owner, op.SourceFullRef, ct) is { } open) return open;
        // Review 370083f1 A-3: the owner's own pending requests count too (a new land of the same unchanged branch,
        // for example to another target, still needs its source). A completed land's request is no longer pending, so
        // this holds only while some land of the branch is unfinished; it fails closed, never deletes early.
        var hit = await store.FindPendingLandRequestAsync(owner, names, ct);
        if (hit is { } pendingLand) return new(pendingLand, "pending_land_request");
        // The brief's card rule: a branch bound to a card that is not Done is kept until the card is Done.
        hit = await store.FindCardNotDoneAsync(owner, names, ct);
        if (hit is { } card) return new(card, "card_not_done");
        return null;
    }
}
