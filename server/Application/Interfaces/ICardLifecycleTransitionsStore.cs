using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the read behind <c>CardLifecycleTransitions.DequeueFinishedCardAsync</c>, on the
/// caller's context. The caller owns the save.
/// </summary>
public interface ICardLifecycleTransitionsStore
{
    /// <summary>
    /// The agent's other queued cards (every card assigned to <paramref name="agentId"/> except
    /// <paramref name="cardId"/>), tracked, in queue position then creation order.
    /// </summary>
    Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct);
}
