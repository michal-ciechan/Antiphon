using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardCommentStore(AppDbContext db) : ICardCommentStore
{
    public Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<List<CardComment>> ListCommentsAsync(Guid cardId, CancellationToken ct) =>
        db.CardComments
            .AsNoTracking()
            .Where(c => c.CardId == cardId)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToListAsync(ct);

    public void AddComment(CardComment comment) => db.CardComments.Add(comment);
}
