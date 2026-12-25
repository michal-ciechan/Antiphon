using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardLifecycleTransitionsStore(AppDbContext db) : ICardLifecycleTransitionsStore
{
    public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) =>
        OrchestratorStore.ReadOtherQueuedCardsAsync(db, agentId, cardId, ct);
}
