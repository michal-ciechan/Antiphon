namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the persistence behind <c>StandingSessionOwnership</c>. Every read is untracked.</summary>
public interface IStandingSessionOwnershipStore
{
    /// <summary>The agents whose persistent-session pointer names <paramref name="sessionId"/> (its "D" text).</summary>
    Task<List<StandingSessionPointer>> ListPointersAsync(string sessionId, CancellationToken ct);

    /// <summary>The distinct non-pool agents that own a task executed in this session.</summary>
    Task<List<Guid>> ListExecutionOwnersAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The distinct non-pool agents with a crash, restart-scheduled or recovered incident on this session.</summary>
    Task<List<Guid>> ListLifecycleIncidentOwnersAsync(Guid sessionId, CancellationToken ct);
}

public sealed record StandingSessionPointer(Guid Id, bool IsPoolDelegate);
