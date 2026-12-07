using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DecisionCardNotifierStore(AppDbContext db) : IDecisionCardNotifierStore
{
    public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().Where(c => c.DigestEnabled).Select(c => c.Id).ToListAsync(ct);

    public Task<List<Card>> ListDecisionCardsAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct) =>
        db.Cards.Where(card => cardIds.Contains(card.Id) && card.Status == CardStatus.NeedsDecision).ToListAsync(ct);
}
