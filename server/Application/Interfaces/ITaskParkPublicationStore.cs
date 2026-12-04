using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Park publication snapshots and guarded receipt and intent writes.</summary>
public interface ITaskParkPublicationStore
{
    bool HasPendingChanges { get; }
    Task<AgentTaskPark?> ReadParkAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<AgentSession?> ReadSessionAsync(Guid? id, CancellationToken ct);
    Task<Guid> ReadLatestBlockAsync(Guid taskId, CancellationToken ct);
    Task<List<AgentTask>> ReadOtherActiveTasksAsync(Guid taskId, CancellationToken ct);
    Task<List<AgentSession>> ReadOtherActiveSessionsAsync(Guid? sessionId, CancellationToken ct);
    Task<bool> HasHandoffAsync(Guid taskId, Guid blockId, Guid parentId, string digest, CancellationToken ct);
    Task<bool> HasUnresolvedCommitAsync(Guid taskId, CancellationToken ct);
    Task<bool> MatchesWorkspaceAsync(AgentTask task, AgentTaskPark park, CancellationToken ct);
    Task<string?> ReadHandoffDigestAsync(AgentTask task, long? sequence, CancellationToken ct);
    Task StampUnloadedHeldAsync(AgentTaskPark park, CancellationToken ct);
    Task HoldAsync(AgentTaskPark park, string reason, DateTime? backoff, CancellationToken ct);
    Task<int> RequestAsync(Guid id, long revision, string identity, string endpoint, DateTime now, CancellationToken ct);
    Task<int> PublishAsync(Guid parkId, long revision, TaskParkPublicationEvidence evidence, string digest,
        bool syncRequired, string reason, DateTime now, CancellationToken ct);
}
