using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardWorktreeMirrorCleanupStore
{
    Task<CardWorktreeCleanupEndpoint> GetEndpointAsync(Guid endpointId, CancellationToken ct);
    Task<bool?> FindPreviewAsync(Guid run, CancellationToken ct);
    Task<AgentTask> GetTaskAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    Task<Card> LockCardAsync(Guid id, CancellationToken ct);
    Task<CardWorktreeCleanupEndpoint> LockEndpointAsync(Guid id, CancellationToken ct);
    Task<AgentTask> LockTaskAsync(Guid id, CancellationToken ct);
    Task ReloadEndpointAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct);
    /// <summary>Own this issued endpoint revision through reply persistence. A stale or busy sender gets no claim.</summary>
    Task<IAsyncDisposable?> TryClaimSendAsync(CardWorktreeCleanupEndpoint endpoint, CancellationToken ct);
    Task<TaskWorktreeMirrorBinding> GetBindingAsync(Guid id, CancellationToken ct);
    Task<Card> GetCardAsync(Guid id, CancellationToken ct);
    Task<Guid> LatestDoneRevisionIdAsync(Guid cardId, CancellationToken ct);
    Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasActiveLandingAsync(Guid taskId, CancellationToken ct);
    Task<bool> HasConfirmedPublicationAsync(Guid id, CancellationToken ct);
    Task<List<WorkspaceUseReservation>> ListActiveReservationsAsync(CancellationToken ct);
    Task<List<AgentTaskLanding>> ListActiveLandingsAsync(Guid taskId, CancellationToken ct);
    void AddReservation(WorkspaceUseReservation reservation);
    Task<IReadOnlyList<string>> ListArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct);
    ICardWorktreeMirrorAdmissionLock MeasureAdmissionLock();
}

/// <summary>Observes the shared workspace admission lock, held through transaction disposal.</summary>
public interface ICardWorktreeMirrorAdmissionLock : IDisposable
{
    Task AcquireAsync(CancellationToken ct);
    void Released();
}
