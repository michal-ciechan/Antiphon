using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IGrokRulesStore
{
    Task<List<Guid>> ReadRecoverableSessionIdsAsync(CancellationToken ct);

    Task<AgentSession> GetSessionAsync(Guid sessionId, CancellationToken ct);

    Task ReloadSessionAsync(AgentSession session, CancellationToken ct);

    Task<bool> IsRefreshMessageAsync(Guid sessionId, Guid id, CancellationToken ct);

    Task<long> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasUncertainDeliveryAsync(Guid sessionId, string launchKey, CancellationToken ct);

    Task LockLaunchBriefAsync(string lockKey, CancellationToken ct);

    Task<AgentTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasDelegationBriefAsync(Guid sessionId, Guid taskId, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ReadRefreshRowsAsync(Guid sessionId, CancellationToken ct);

    Task<List<TranscriptEntry>> ReadTranscriptAsync(Guid sessionId, long floor, CancellationToken ct);

    Task<long> ReadQueueSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<Guid?> FindAgentIdAsync(string sessionText, CancellationToken ct);

    /// <summary>The newest active task, for a text only. Two active tasks are no error here.</summary>
    Task<Guid?> FindActiveTaskIdAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasIncidentAsync(Guid id, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    void AddRefreshRow(SessionQueuedMessage row);
}
