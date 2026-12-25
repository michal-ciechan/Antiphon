using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>AgentTaskWorktreeBaseResolver</c>, on one context. Every read is
/// untracked.
/// </summary>
public interface IAgentTaskWorktreeBaseResolverStore
{
    /// <summary>The card-sibling inventory reads on the same context.</summary>
    ICardSiblingInventoryStore Siblings { get; }

    /// <summary>The project's configured base branch, or null (also when the project is missing).</summary>
    Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken token);

    /// <summary>
    /// Whether a task other than <paramref name="task"/> and <paramref name="row"/> is Queued, Dispatched, Working or
    /// Blocked in <paramref name="row"/>'s worktree (as its worktree or its working directory).
    /// </summary>
    Task<bool> HasOpenWriterAsync(AgentTask task, AgentTask row, CancellationToken token);
}
