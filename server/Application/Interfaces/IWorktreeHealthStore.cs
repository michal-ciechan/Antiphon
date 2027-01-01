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
    /// <summary>Distinct scan roots, retaining the identities of RefOnly sources whose branch can name another task.</summary>
    Task<List<WorktreeHealthSource>> LoadSourcesAsync(CancellationToken ct);

    /// <summary>All tasks with a requested short id, including collisions and tasks without workspace columns.</summary>
    Task<List<WorktreeHealthTaskFacts>> LoadTasksAsync(IReadOnlySet<string> shortIds, CancellationToken ct);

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

public sealed record WorktreeHealthSource(string RepoPath, Guid[] RefOnlyTaskIds);

public sealed record WorktreeHealthTaskFacts(
    Guid Id,
    AgentTaskStatus Status,
    string? RepoPath,
    string? WorktreePath,
    string? WorktreeBranch,
    DesktopWorkspaceKind DesktopWorkspaceKind,
    Guid? TaskRefWorkspaceBindingId);
