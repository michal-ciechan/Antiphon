using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>What a rules read that is not typed yet waits for. TaskId is the newest active task of the session.</summary>
public sealed record GrokRulesWait(Guid? TaskId, bool Working, bool QuestionOpen, Guid? StandingSessionId = null)
{
    /// <summary>The incident of a long wait. Its id is the id of the queue row, and it is shown only while that row waits.</summary>
    public const string IncidentReason = "grok_rules_refresh_waiting";
}

/// <summary>A transcript row as the rules read is judged: prompts, answers, turn ends, compactions and provider errors.</summary>
public sealed record GrokRulesTurnRow(
    Guid Id, long Sequence, string Kind, string? Text, string? StopReason, bool? IsApiError, DateTime CreatedAt);

public interface IGrokRulesStore
{
    Task<List<Guid>> ReadRecoverableSessionIdsAsync(CancellationToken ct);

    Task<AgentSession> GetSessionAsync(Guid sessionId, CancellationToken ct);

    Task ReloadSessionAsync(AgentSession session, CancellationToken ct);

    Task<bool> IsRefreshMessageAsync(Guid sessionId, Guid id, CancellationToken ct);

    Task<long> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasUncertainDeliveryAsync(Guid sessionId, string launchKey, CancellationToken ct);

    Task LockLaunchBriefAsync(string lockKey, CancellationToken ct);

    /// <summary>Queue operations on the same transaction as the rules recovery reads.</summary>
    ISessionMessageQueueStore Queue { get; }

    /// <summary>Read without tracking so the lookup under the brief lock sees the latest attempt.</summary>
    Task<AgentTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ReadBriefCandidatesAsync(Guid sessionId, Guid taskId, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ReadRefreshRowsAsync(Guid sessionId, CancellationToken ct);

    Task<List<GrokRulesTurnRow>> ReadTranscriptAsync(Guid sessionId, long floor, CancellationToken ct);

    /// <summary>
    /// The launch has its read, every read of the session is acknowledged, and every compaction after the floor has
    /// one. A ready session in this state has nothing to reconcile.
    /// </summary>
    Task<bool> IsSettledAsync(Guid sessionId, string launchKey, long floor, CancellationToken ct);

    Task<long> ReadQueueSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<Guid?> FindAgentIdAsync(string sessionText, CancellationToken ct);

    Task<GrokRulesWait> ReadWaitAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasIncidentAsync(Guid id, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    void AddRefreshRow(SessionQueuedMessage row);
}
