using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the session reads behind <c>AgentChannelService</c>. Every read is untracked and
/// includes the session's card. "Source" sessions are Starting or Running, "target" sessions Running.
/// </summary>
public interface IAgentChannelStore
{
    /// <summary>The mention source, whatever its status (its liveness was already observed), or null.</summary>
    Task<AgentSession?> FindObservedSourceAsync(Guid sourceSessionId, CancellationToken ct);

    /// <summary>The mention source when it is Starting or Running, or null.</summary>
    Task<AgentSession?> FindMentionSourceAsync(Guid sourceSessionId, CancellationToken ct);

    /// <summary>The session when it is Starting or Running, or null.</summary>
    Task<AgentSession?> FindSourceAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session when it is Running, or null.</summary>
    Task<AgentSession?> FindTargetAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The Running sessions other than <paramref name="source"/> on its card's board that are live (or pending on a
    /// runner).
    /// </summary>
    Task<List<AgentSession>> ListMentionTargetsAsync(
        AgentSession source, HashSet<Guid> liveSessionIds, IReadOnlyList<string> pendingRunnerIds, CancellationToken ct);
}
