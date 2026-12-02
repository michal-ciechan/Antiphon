using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardWorktreeCleanupStore
{
    Task<CardWorktreeCleanupTarget> ReadTargetWithEndpointsAsync(Guid id, CancellationToken ct);
    Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<Card?> FindCardAsync(Guid id, CancellationToken ct);
    Task<CardRevision?> FindDoneRevisionAsync(Guid cardId, CancellationToken ct);
    Task<CardWorktreeCleanup?> FindCleanupAsync(Guid cardId, Guid revisionId, CancellationToken ct);
    Task<List<CardWorktreeCleanupTarget>> ReadTargetsAsync(Guid cleanupId, CancellationToken ct);
    Task<List<AgentTask>> ReadCardTasksAsync(Guid cardId, CancellationToken ct);
    Task<List<TaskWorktreeMirrorBinding>> ReadMirrorBindingsAsync(Guid[] taskIds, CancellationToken ct);
    Task<List<CardWorktreeCleanupEndpoint>> ReadMirrorEndpointsAsync(Guid cleanupId, CancellationToken ct);
    Task<List<Guid>> ReadCommittedTargetIdsAsync(Guid cardId, Guid revisionId, CancellationToken ct);
    Task<List<CardWorktreeCleanupEndpoint>> ReadRevocableEndpointsAsync(Guid cardId, Guid? revisionId, CancellationToken ct);
    void Add(CardWorktreeCleanup cleanup);
    void Add(CardWorktreeCleanupTarget target);
    void Add(CardWorktreeCleanupEndpoint endpoint);
}
