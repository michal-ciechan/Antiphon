using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardWorktreeExecutorStore
{
    Task<CardWorktreeCleanupEndpoint> GetEndpointAsync(Guid endpointId, CancellationToken ct);
    Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct);
    Task<TaskWorktreeRetirement> GetRetirementAsync(Guid retirementId, CancellationToken ct);
    Task<IReadOnlyList<string>> ListArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct);
    Task<TaskWorktreeRetirement?> FindActiveRetirementAsync(Guid taskId, int attempt, CancellationToken ct);
    ICardWorktreeMirrorAdmissionLock MeasureAdmissionLock();
    Task<Card> LockCardAsync(Guid cardId, CancellationToken ct);
    Task<Guid> LatestDoneRevisionIdAsync(Guid cardId, CancellationToken ct);
    Task<AgentTask> LockTaskAsync(Guid taskId, CancellationToken ct);
    void AddRetirement(TaskWorktreeRetirement retirement);
    void AddAttempt(TaskWorktreeRetirementAttempt attempt);
    void AddReservation(WorkspaceUseReservation reservation);
    Task<bool?> FindPreviewAsync(Guid runId, CancellationToken ct);
    Task<Card> GetCardAsync(Guid cardId, CancellationToken ct);
    Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasActiveLandingAsync(Guid taskId, CancellationToken ct);
    Task<List<CleanupTaskCoordinates>> ListOtherTaskCoordinatesAsync(Guid taskId, CancellationToken ct);
    Task<AgentTaskLanding?> FindLandingAsync(Guid landingId, Guid taskId, CancellationToken ct);
    Task ReloadEndpointAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct);
    Task<List<WorkspaceUseReservation>> ListActiveReservationsAsync(CancellationToken ct);
}

public sealed record CleanupTaskCoordinates(string? WorktreePath, string? WorktreeBranch);
