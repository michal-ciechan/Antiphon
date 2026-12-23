using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ISessionReconciliationStore
{
    Task<List<ResumeFence>> ListPendingCancellationsAsync(DateTime now, CancellationToken ct);

    Task<bool> SettleCancellationAsync(ResumeFence fence, bool confirmed, DateTime now, CancellationToken ct);

    Task<List<AgentSession>> ListLiveAsync(SessionStatus[] liveStatuses, string? ownerRunnerId, CancellationToken ct);

    Task<List<AgentSession>> ListTerminalAsync(Guid[] exitedIds, string? ownerRunnerId, CancellationToken ct);

    Task ReloadAsync(AgentSession row, CancellationToken ct);

    Task ReloadAsync(Agent row, CancellationToken ct);

    bool HasChanges();

    Task<List<InterruptedLaunchCandidate>> ListInterruptedLaunchCandidatesAsync(string? owner, CancellationToken ct);

    Task<bool> BlocksLaunchResumeAsync(Guid sessionId, DateTime generation, CancellationToken ct);

    void AddIncident(AgentIncident row);

    Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct);

    Task<Dictionary<Guid, AgentSession>> FindSessionsAsync(List<Guid> ids, CancellationToken ct);

    Task PersistEscalationIncidentAsync(AgentIncident incident, CancellationToken ct);

    Task<Agent?> FindClaimantAsync(Guid sessionId, CancellationToken ct);

    Task<List<Agent>> ListRunningAgentsAsync(CancellationToken ct);

    Task<bool> HasLiveSessionAsync(Guid sessionId, SessionStatus[] liveStatuses, CancellationToken ct);

    Task<List<Guid>> ListKnownIdsAsync(List<Guid> runningIds, CancellationToken ct);

    Task<int> CountLiveAsync(SessionStatus[] liveStatuses, CancellationToken ct);

    /// <summary>Latest Dispatched task on the session that still has a dispatch timestamp.</summary>
    Task<(Guid TaskId, DateTime DispatchedAt)?> FindUndeliveredDispatchAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Cancels a Dispatched Check on this session when its subject is already settled.</summary>
    Task<bool> CancelSettledSubjectCheckAsync(Guid sessionId, DateTime utcNow, CancellationToken ct);
}

/// <summary>
/// A pass 1c candidate (tracked) and whether its session carries a Dispatched Check task. The flag rides
/// the candidate select so only a Check session pays for the CARD-2400 settled-subject lookup.
/// </summary>
public sealed record InterruptedLaunchCandidate(AgentSession Session, bool HasDispatchedCheck);
