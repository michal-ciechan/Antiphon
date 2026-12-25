using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the agent, session, attachment, supervision, queue, transcript and incident reads
/// behind <c>PolicyRefreshService</c>. Every read is untracked except <see cref="ReadSessionAsync"/>, whose row the
/// notify lane stamps and saves through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IPolicyRefreshStore
{
    /// <summary>Non-pool agents with a persistent session pointer.</summary>
    Task<List<Agent>> ListStandingAgentsAsync(CancellationToken ct);

    /// <summary>The Running sessions among <paramref name="sessionIds"/>, by id.</summary>
    Task<Dictionary<Guid, AgentSession>> ListRunningSessionsAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>The agent; null when it is gone.</summary>
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>The session when it is Running; null otherwise.</summary>
    Task<AgentSession?> FindRunningSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The agent's bundle attachment rows, in composition order.</summary>
    Task<List<AgentBundleKey>> ReadBundleAttachmentsAsync(Guid agentId, CancellationToken ct);

    /// <summary>The session row, tracked (it must exist).</summary>
    Task<AgentSession> ReadSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The agent's supervision state; null when it has none.</summary>
    Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct);

    /// <summary>The transcript working read, tagged with <paramref name="caller"/> for the diagnostics counter.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>
    /// Whether a non-canceled queue row is Pending, Sent without a delivery verdict, or a channel row whose reply is not
    /// settled.
    /// </summary>
    Task<bool> HasBlockingQueueRowAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The newest transcript entry's timestamp (its creation time when it has none); null for no entries.</summary>
    Task<DateTime?> ReadNewestTranscriptAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether a PolicyRefreshed, PolicyRefreshFailed or PolicyDriftNotified incident was raised since <paramref name="since"/>.</summary>
    Task<bool> HasPolicyActionSinceAsync(Guid agentId, DateTime since, CancellationToken ct);

    /// <summary>The session's status; null when the row is gone.</summary>
    Task<SessionStatus?> ReadSessionStatusAsync(Guid sessionId, CancellationToken ct);
}
