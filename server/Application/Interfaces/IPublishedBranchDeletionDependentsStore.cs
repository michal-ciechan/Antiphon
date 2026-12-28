namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked per-term reads behind <c>PublishedBranchDeletionDependents.FindAsync</c>.
/// "Open" is Queued, Dispatched, Working or Blocked; <c>names</c> is every spelling of the landed branch. Each read
/// answers one task id or null.
/// </summary>
public interface IPublishedBranchDeletionDependentsStore
{
    /// <summary>The owner task itself, when it is open again.</summary>
    Task<Guid?> FindOpenOwnerAsync(Guid owner, CancellationToken ct);

    /// <summary>Another open task whose worktree base branch is one of <paramref name="names"/>.</summary>
    Task<Guid?> FindOpenOnBaseBranchAsync(Guid owner, string[] names, CancellationToken ct);

    /// <summary>Another open task whose worktree base task is the owner.</summary>
    Task<Guid?> FindOpenOnBaseTaskAsync(Guid owner, CancellationToken ct);

    /// <summary>Another open task that requested the owner as its worktree base task.</summary>
    Task<Guid?> FindOpenRequestingBaseTaskAsync(Guid owner, CancellationToken ct);

    /// <summary>Another open task repairing the owner (CARD-0753).</summary>
    Task<Guid?> FindOpenRepairAsync(Guid owner, CancellationToken ct);

    /// <summary>Another open task on one of <paramref name="names"/>.</summary>
    Task<Guid?> FindOpenOnSameBranchAsync(Guid owner, string[] names, CancellationToken ct);

    /// <summary>What every other open task says about a task or a branch and none of the reads above asks for.</summary>
    Task<List<OpenTaskBranchLinks>> ListOpenLinksAsync(Guid owner, CancellationToken ct);

    /// <summary>A pending land request of the owner or of any task on one of <paramref name="names"/>.</summary>
    Task<Guid?> FindPendingLandRequestAsync(Guid owner, string[] names, CancellationToken ct);

    /// <summary>The owner or a task on one of <paramref name="names"/> bound to a card that is not Done.</summary>
    Task<Guid?> FindCardNotDoneAsync(Guid owner, string[] names, CancellationToken ct);
}

/// <summary>The tasks and the refs, in any spelling git resolves, that one open task names.</summary>
public sealed record OpenTaskBranchLinks(Guid Id, Guid? ParentTaskId, Guid? FollowUpOfTaskId, Guid? ReviewSubjectTaskId,
    Guid? VerificationSubjectTaskId, string? MergeTargetRef, string? WorktreeBaseRequestedRef, string? WorktreeBaseRef,
    string? WorktreeBaseBranch);
