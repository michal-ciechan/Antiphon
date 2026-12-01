using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="ICardIdentifierReader"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class CardIdentifierReader(AppDbContext db) : ICardIdentifierReader
{
    public async Task<IReadOnlyList<string>> IdentifiersForBoardAsync(Guid boardId, CancellationToken ct) =>
        await db.Cards
            .Where(c => c.BoardId == boardId)
            .Select(c => c.Identifier)
            .ToListAsync(ct);
}
