using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the session snapshot read behind <c>SessionDeliveryProfile.ForSessionAsync</c>.</summary>
public interface ISessionDeliveryProfileStore
{
    /// <summary>The session's backend, runner and kind, untracked; null when no such session exists.</summary>
    Task<SessionDeliverySnapshot?> FindSnapshotAsync(Guid sessionId, CancellationToken ct);
}

public sealed record SessionDeliverySnapshot(SessionBackend SessionBackend, string? RunnerId, AgentKind AgentKind);
