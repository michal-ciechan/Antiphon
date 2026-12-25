using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>HerdrLane</c>, on the caller's context and transaction: the
/// launch-context project reads and the placement row lock.
/// </summary>
public interface IHerdrLaneStore : IHerdrLaunchContextStore
{
    /// <summary>
    /// The agent for a placement edit, locked <c>FOR UPDATE</c> (a standing specialist seat's owner row first) and
    /// reloaded, or null. The caller owns the transaction.
    /// </summary>
    Task<Agent?> LoadForPlacementEditAsync(Guid agentId, CancellationToken ct);
}
