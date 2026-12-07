using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RoutingPinStore(AppDbContext db) : IRoutingPinStore
{
    public Task<List<RoutingPin>> ListActiveForGrainAsync(Guid? cardId, AgentTaskRole role, CancellationToken ct)
    {
        var query = db.RoutingPins.Where(p => p.ClearedAt == null && p.Role == role);
        query = cardId is Guid id
            ? query.Where(p => p.CardId == id)
            : query.Where(p => p.CardId == null);
        return query.ToListAsync(ct);
    }

    public Task<RoutingPin?> FindForScheduledAdmissionAsync(Guid? cardId, AgentTaskRole role, DateTime now, CancellationToken ct) =>
        db.RoutingPins.AsNoTracking()
            .Where(p => p.Role == role && p.ClearedAt == null
                && (p.CardId == null || p.CardId == cardId)
                && (p.NotAfter == null || p.NotAfter > now))
            .OrderBy(p => p.CardId.HasValue)
            .FirstOrDefaultAsync(ct);

    public Task<List<RoutingPin>> ListActiveAsync(Guid? cardId, AgentTaskRole? role, CancellationToken ct)
    {
        var query = db.RoutingPins.AsNoTracking().Where(p => p.ClearedAt == null);
        if (cardId is { } id)
        {
            // A card query includes the stage-wide rows: those are what applies when the card has
            // no pin of its own, so hiding them would answer the wrong question.
            query = query.Where(p => p.CardId == id || p.CardId == null);
        }

        if (role is { } wanted)
            query = query.Where(p => p.Role == wanted);

        return query.OrderBy(p => p.Role).ThenBy(p => p.CardId).ToListAsync(ct);
    }

    public Task<List<RoutingPin>> ListExpiredAsync(DateTime now, CancellationToken ct) =>
        db.RoutingPins
            .Where(p => p.ClearedAt == null && p.NotAfter != null && p.NotAfter <= now)
            .ToListAsync(ct);

    public Task<RoutingPin?> FindAsync(Guid id, CancellationToken ct) =>
        db.RoutingPins.FirstOrDefaultAsync(p => p.Id == id, ct);

    public void Add(RoutingPin pin) => db.RoutingPins.Add(pin);

    public Task<RoutingPinAgent?> ReadAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => new RoutingPinAgent(a.Id, a.Name, a.IsPoolDelegate))
            .FirstOrDefaultAsync(ct);

    public Task<bool> CardExistsAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().AnyAsync(c => c.Id == cardId, ct);

    public Task<CardScopeResult> ResolveCardIdentifierAsync(string canonical, CancellationToken ct) =>
        CardIdentifierScope.ResolveAsync(db, canonical, CardScopeContext.None, ct);

    public Task<Dictionary<Guid, string>> ReadIdentifiersAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => cardIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Identifier, ct);

    public Task<string?> ReadIdentifierAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId).Select(c => c.Identifier)
            .FirstOrDefaultAsync(ct);
}
