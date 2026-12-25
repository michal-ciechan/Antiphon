using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskCardBinderStore(AppDbContext db) : IAgentTaskCardBinderStore
{
    public async Task<AgentTaskBoundCardRow?> FindInheritedCardAsync(Guid inheritedId, CancellationToken ct)
    {
        var card = await db.Cards.AsNoTracking()
            .Where(c => c.Id == inheritedId)
            .Select(c => new { c.Id, c.Identifier })
            .FirstOrDefaultAsync(ct);
        return card is null ? null : new AgentTaskBoundCardRow(card.Id, card.Identifier);
    }

    public async Task<AgentTaskBoundCardRow?> FindCardByIdAsync(Guid cardGuid, CancellationToken ct)
    {
        var card = await db.Cards.AsNoTracking()
            .Where(c => c.Id == cardGuid)
            .Select(c => new { c.Id, c.Identifier })
            .FirstOrDefaultAsync(ct);
        return card is null ? null : new AgentTaskBoundCardRow(card.Id, card.Identifier);
    }

    public Task<CardScopeResult> ResolveIdentifierAsync(string canonical, CardScopeContext context, CancellationToken ct) =>
        CardIdentifierScope.ResolveAsync(db, canonical, context, ct);
}
