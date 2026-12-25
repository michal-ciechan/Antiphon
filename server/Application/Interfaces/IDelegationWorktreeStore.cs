namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>DelegationWorktreeService</c>, on the scope's context. A service
/// built without a store (harnesses with no database) skips them, as it skipped them without a context.
/// </summary>
public interface IDelegationWorktreeStore
{
    /// <summary>The project's configured base branch, untracked, or null (first row).</summary>
    Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct);

    /// <summary>The card's identifier, untracked, or null (a single-row read).</summary>
    Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct);

    /// <summary>Whether the task has a park row.</summary>
    Task<bool> IsParkedAsync(Guid taskId, CancellationToken ct);
}
