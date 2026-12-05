using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>WorktreeHealthService</c>. Findings returned by
/// <see cref="FindOpenAsync"/> and <see cref="LoadUnclearedAsync"/> are tracked: the service edits them and
/// <see cref="IUnitOfWork.SaveAsync"/> commits those edits together with every <see cref="Add"/>.
/// </summary>
public interface IWorktreeHealthStore
{
    /// <summary>Every task's identity and workspace columns, untracked.</summary>
    Task<List<WorktreeHealthTaskFacts>> LoadTasksAsync(CancellationToken ct);

    /// <summary>
    /// The stored, uncleared finding for this repo, branch and shape (tracked), or null. It reads stored rows only:
    /// a finding staged with <see cref="Add"/> and not yet saved is not found.
    /// </summary>
    Task<WorktreeHealthFinding?> FindOpenAsync(string repoPath, string branch, WorktreeHealthShape shape, CancellationToken ct);

    void Add(WorktreeHealthFinding finding);

    /// <summary>Every stored uncleared finding, tracked.</summary>
    Task<List<WorktreeHealthFinding>> LoadUnclearedAsync(CancellationToken ct);

    /// <summary>Every stored uncleared finding, untracked, oldest first.</summary>
    Task<List<WorktreeHealthFinding>> LoadLiveAsync(CancellationToken ct);
}

public sealed record WorktreeHealthTaskFacts(
    Guid Id,
    AgentTaskStatus Status,
    string? RepoPath,
    string? WorktreePath,
    string? WorktreeBranch,
    DesktopWorkspaceKind DesktopWorkspaceKind,
    Guid? TaskRefWorkspaceBindingId);
