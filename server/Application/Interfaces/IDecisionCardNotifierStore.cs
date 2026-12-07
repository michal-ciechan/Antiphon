using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>DecisionCardNotifier</c>, on the scope's context. The cards are
/// tracked, and the stamp is saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IDecisionCardNotifierStore
{
    /// <summary>The ids of the digest-enabled chat channels, untracked.</summary>
    Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct);

    /// <summary>The cards among <paramref name="cardIds"/> still in NeedsDecision, tracked.</summary>
    Task<List<Card>> ListDecisionCardsAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct);
}
