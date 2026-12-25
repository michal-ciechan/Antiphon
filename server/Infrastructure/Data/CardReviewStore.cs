using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardReviewStore(AppDbContext db) : ICardReviewStore
{
    public Task<Card?> FindCardForReviewAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .AsNoTracking()
            .Include(c => c.Board).ThenInclude(b => b.Project)
            .Include(c => c.CurrentWorktree)
            .Include(c => c.AgentSessions)
            .Include(c => c.RunAttempts)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);
}
