using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #182: <see cref="ICardGrillStore"/> on the Antiphon database.</summary>
public sealed class CardGrillStore(AppDbContext db) : ICardGrillStore
{
    public async Task AddSessionAsync(CardGrillSession session, CancellationToken ct)
    {
        db.Set<CardGrillSession>().Add(session);
        await db.SaveChangesAsync(ct);
        db.Entry(session).State = EntityState.Detached;
    }

    public Task<CardGrillSession?> GetSessionAsync(Guid cardId, Guid sessionId, CancellationToken ct) =>
        db.Set<CardGrillSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId && s.CardId == cardId, ct);

    public async Task<IReadOnlyList<CardGrillSession>> ListSessionsAsync(Guid cardId, CancellationToken ct) =>
        await db.Set<CardGrillSession>().AsNoTracking().Where(s => s.CardId == cardId).OrderByDescending(s => s.CreatedAt).ToListAsync(ct);

    public async Task<bool> TryUpdateSessionAsync(CardGrillSession session, int expectedVersion, CancellationToken ct)
    {
        var rows = await db.Set<CardGrillSession>()
            .Where(s => s.Id == session.Id && s.Version == expectedVersion)
            .ExecuteUpdateAsync(set => set
                .SetProperty(s => s.StateJson, session.StateJson)
                .SetProperty(s => s.Version, session.Version)
                .SetProperty(s => s.LastSeq, session.LastSeq)
                .SetProperty(s => s.Topic, session.Topic)
                .SetProperty(s => s.ReopenedJson, session.ReopenedJson)
                .SetProperty(s => s.FiredCheckpointsJson, session.FiredCheckpointsJson)
                .SetProperty(s => s.UpdatedAt, session.UpdatedAt), ct);
        return rows == 1;
    }

    public async Task AddEventAsync(CardGrillEvent grillEvent, CancellationToken ct)
    {
        db.Set<CardGrillEvent>().Add(grillEvent);
        await db.SaveChangesAsync(ct);
        db.Entry(grillEvent).State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<CardGrillEvent>> ListEventsAsync(Guid sessionId, CancellationToken ct) =>
        await db.Set<CardGrillEvent>().AsNoTracking().Where(e => e.SessionId == sessionId).OrderBy(e => e.Seq).ToListAsync(ct);

    public async Task MarkDeliveredAsync(IReadOnlyCollection<Guid> eventIds, Guid agentSessionId, DateTime at, CancellationToken ct)
    {
        if (eventIds.Count == 0)
            return;
        await db.Set<CardGrillEvent>().Where(e => eventIds.Contains(e.Id) && e.DeliveredAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.DeliveredAt, at).SetProperty(e => e.DeliveredTo, agentSessionId), ct);
    }

    public async Task AddAnswerAsync(CardGrillAnswer answer, CancellationToken ct)
    {
        db.Set<CardGrillAnswer>().Add(answer);
        await db.SaveChangesAsync(ct);
        db.Entry(answer).State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<CardGrillAnswer>> ListAnswersAsync(Guid sessionId, CancellationToken ct) =>
        await db.Set<CardGrillAnswer>().AsNoTracking().Where(a => a.SessionId == sessionId).OrderBy(a => a.At).ThenBy(a => a.Id).ToListAsync(ct);

    public async Task AddPageAsync(CardAgentPage page, CancellationToken ct)
    {
        db.Set<CardAgentPage>().Add(page);
        await db.SaveChangesAsync(ct);
        db.Entry(page).State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<CardAgentPage>> ListPagesAsync(Guid cardId, CancellationToken ct) =>
        await db.Set<CardAgentPage>().AsNoTracking().Where(p => p.CardId == cardId)
            .OrderBy(p => p.Name).ThenByDescending(p => p.Version).ToListAsync(ct);

    public Task<CardAgentPage?> GetPageAsync(Guid cardId, string name, int? version, Guid? sessionId, CancellationToken ct)
    {
        var pages = db.Set<CardAgentPage>().AsNoTracking().Where(p => p.CardId == cardId && p.Name == name);
        if (sessionId is { } session)
            pages = pages.Where(p => p.SessionId == session);
        if (version is { } v)
            pages = pages.Where(p => p.Version == v);
        return pages.OrderByDescending(p => p.Version).FirstOrDefaultAsync(ct);
    }

    public async Task AddProposalAsync(CardChangeProposal proposal, CancellationToken ct)
    {
        db.Set<CardChangeProposal>().Add(proposal);
        await db.SaveChangesAsync(ct);
        db.Entry(proposal).State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<CardChangeProposal>> ListProposalsAsync(Guid cardId, CancellationToken ct) =>
        await db.Set<CardChangeProposal>().AsNoTracking().Where(p => p.CardId == cardId).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);

    public Task<CardChangeProposal?> GetProposalAsync(Guid cardId, Guid proposalId, CancellationToken ct) =>
        db.Set<CardChangeProposal>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == proposalId && p.CardId == cardId, ct);

    public async Task SaveProposalAsync(CardChangeProposal proposal, CancellationToken ct)
    {
        db.Set<CardChangeProposal>().Update(proposal);
        await db.SaveChangesAsync(ct);
        db.Entry(proposal).State = EntityState.Detached;
    }
}

/// <summary>GitHub #182: <see cref="IInboxStore"/> on the Antiphon database.</summary>
public sealed class InboxStore(AppDbContext db) : IInboxStore
{
    public async Task AddAsync(IReadOnlyCollection<InboxItem> items, CancellationToken ct)
    {
        if (items.Count == 0)
            return;
        db.Set<InboxItem>().AddRange(items);
        await db.SaveChangesAsync(ct);
        foreach (var item in items)
            db.Entry(item).State = EntityState.Detached;
    }

    public async Task<IReadOnlyList<InboxItem>> ListAsync(string recipient, bool unreadOnly, int limit, CancellationToken ct)
    {
        var items = db.Set<InboxItem>().AsNoTracking().Where(i => i.Recipient == recipient);
        if (unreadOnly)
            items = items.Where(i => i.ReadAt == null);
        return await items.OrderByDescending(i => i.CreatedAt).Take(limit).ToListAsync(ct);
    }

    public async Task<bool> MarkReadAsync(Guid id, string recipient, DateTime at, CancellationToken ct) =>
        await db.Set<InboxItem>().Where(i => i.Id == id && i.Recipient == recipient)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.ReadAt, i => i.ReadAt ?? at), ct) == 1;
}
