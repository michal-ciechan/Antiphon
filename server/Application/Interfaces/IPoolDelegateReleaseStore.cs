using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the session and incident reads behind <c>PoolDelegateRelease</c>, and the incident it
/// stages on the caller's unit of work (never saved here).
/// </summary>
public interface IPoolDelegateReleaseStore
{
    /// <summary>The session's status and runner, read fresh and untracked; null when the row is gone.</summary>
    Task<PoolDelegateSessionState?> ReadSessionStateAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Whether a DelegateReleaseUnresolved incident for this (agent, session) is already staged on this unit of work
    /// or stored.
    /// </summary>
    Task<bool> HasReleaseUnresolvedAsync(Guid agentId, Guid? sessionId, CancellationToken ct);

    /// <summary>Stages a new incident for the caller's next save.</summary>
    void AddIncident(AgentIncident incident);
}

public sealed record PoolDelegateSessionState(SessionStatus Status, string? RunnerId);
