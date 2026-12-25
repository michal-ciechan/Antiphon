using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>AgentTaskLandSourceResolver</c>. The landing reads are
/// tracked (the resolver hands them on as the active operation); every other read is untracked. Each method keeps
/// the name the resolver's query captured, so the SQL parameters are unchanged.
/// </summary>
public interface IAgentTaskLandSourceStore
{
    ITaskWorkspaceContextStore WorkspaceContexts { get; }

    ILandApprovalStore Approvals { get; }

    ILandRecoveryWitnessStore Witnesses { get; }

    /// <summary>Reloads the tracked request from the database.</summary>
    Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct);

    /// <summary>The task's active landing when its source is already resolved, tracked.</summary>
    Task<AgentTaskLanding?> FindResolvedLandingAsync(Guid id, AgentTask task, CancellationToken ct);

    /// <summary>The task's active landing before a new operation is derived, tracked.</summary>
    Task<AgentTaskLanding?> FindPredecessorLandingAsync(Guid activeId, AgentTask task, CancellationToken ct);

    /// <summary>The landing the new operation supersedes, tracked; throws when it is missing.</summary>
    Task<AgentTaskLanding> GetPreviousLandingAsync(Guid existingId, CancellationToken ct);

    Task<AgentTask?> FindRecoverySourceAsync(Guid sourceId, CancellationToken ct);

    /// <summary>Whether the source task has a pending land request of its own.</summary>
    Task<bool> SourceHasPendingRequestAsync(AgentTask source, CancellationToken ct);

    Task<AgentTaskLandRequest?> FindSupersededRequestAsync(Guid oldId, CancellationToken ct);

    /// <summary>The request's committed row.</summary>
    Task<AgentTaskLandRequest?> FindCommittedRequestAsync(AgentTaskLandRequest request, CancellationToken ct);

    /// <summary>The request's owning task's committed row.</summary>
    Task<AgentTask?> FindRequestOwnerAsync(AgentTaskLandRequest request, CancellationToken ct);
}
