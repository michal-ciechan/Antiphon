namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the two reads behind <c>SessionOwnerLookup.ResolveOwningAgentIdAsync</c>.</summary>
public interface ISessionOwnerLookupStore
{
    /// <summary>The first agent whose persistent-session pointer is <paramref name="sessionId"/>.</summary>
    Task<Guid?> FindStandingOwnerAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The agent of the session's newest task (by dispatch, else creation) whose agent row still exists; null when
    /// none does.
    /// </summary>
    Task<Guid?> FindNewestExistingTaskAgentAsync(Guid sessionId, CancellationToken ct);
}
