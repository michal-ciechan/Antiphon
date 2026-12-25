using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked attachment, board, project and incident reads behind
/// <c>OrchestratorWorkspaceWarningService</c>, and the incident it stages for the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IOrchestratorWorkspaceWarningStore
{
    /// <summary>The agent's bundle attachment rows, in composition order.</summary>
    Task<List<AgentBundleKey>> ReadBundleAttachmentsAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// Whether the board exists, and its project id. A missing board is <c>(false, Guid.Empty)</c>.
    /// </summary>
    Task<(bool Found, Guid ProjectId)> ReadBoardProjectAsync(Guid boardId, CancellationToken ct);

    /// <summary>The project, untracked; null when it is gone.</summary>
    Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct);

    /// <summary>
    /// Projects whose stored repository path matches the <c>WorkingDirectoryIdentity.CandidatePattern</c>
    /// <paramref name="pattern"/> (a superset; the caller refines with <c>WorkingDirectoryIdentity.Same</c>), untracked.
    /// </summary>
    Task<List<Project>> ListRepositoryPathCandidatesAsync(string pattern, CancellationToken ct);

    /// <summary>Whether the agent already has an OrchestratorWorkspaceUnconfigured incident with this key.</summary>
    Task<bool> HasWarningAsync(Guid agentId, string key, CancellationToken ct);

    /// <summary>Stages a new incident for the next save.</summary>
    void AddIncident(AgentIncident incident);
}
