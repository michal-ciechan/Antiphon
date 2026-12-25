using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IWorktreeRemovalEvidenceStore
{
    Task<AgentTaskLanding?> ReadLandingAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<VerificationExecution>> ReadExecutionsAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasLiveSessionAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct);
    Task<bool> HasLiveAgentAsync(Guid? agentId, CancellationToken ct);
    Task<IReadOnlyList<string?>> ReadLivePathsAsync(Guid taskId, CancellationToken ct);
    Task<TaskWorktreeRetirement?> ReadRetirementAsync(Guid? id, CancellationToken ct);
    Task<bool> HasCardDoneIntentAsync(Guid retirementId, Guid? commandIntentId, CancellationToken ct);
    Task<CardWorktreeCleanupEndpoint?> ReadEndpointAsync(Guid id, CancellationToken ct);
    Task<bool> HasPendingCleanupAsync(Guid operationId, Guid taskId, Guid publicationId, CancellationToken ct);
    Task<IReadOnlyList<WorkspaceUseReservation>> ReadHistoricalFencesAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasRetirementReservationAsync(Guid retirementId, CancellationToken ct);
    Task<IReadOnlyList<string>> ReadArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct);
    Task<AgentTask?> LockTaskForRemovalAsync(Guid taskId, CancellationToken ct);
}
