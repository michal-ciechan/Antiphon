using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionStateDeletionStore(AppDbContext db) : ISessionStateDeletionStore
{
    public async Task<bool> TryLockMembershipAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct)
    {
        if (boardIds.Count == 0)
            return true;

        // Card writers take the card before task/evidence rows or a move's target column.
        // A new card checks its column FK before its board FK. Take those parents in the
        // same order so the insert cannot hold a column while waiting on our board lock.
        var ids = boardIds.ToArray();
        var lockedCards = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "Cards" WHERE "BoardId" = ANY({ids}) ORDER BY "Id" FOR UPDATE
            """).CountAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "BoardColumns" WHERE "BoardId" = ANY({ids}) ORDER BY "Id" FOR UPDATE
            """, ct);
        await db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM "Boards" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR UPDATE
            """, ct);

        // Locked cards cannot leave. A fresh READ COMMITTED snapshot also sees any card
        // that committed before we secured its parents, even if it has no sessions yet.
        return lockedCards == await db.Cards.CountAsync(c => ids.Contains(c.BoardId), ct);
    }

    public async Task<Guid[]> SessionIdsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct)
    {
        if (boardIds.Count == 0)
            return [];

        return await (
            from session in db.AgentSessions
            join card in db.Cards on session.CardId equals card.Id
            where boardIds.Contains(card.BoardId)
            select session.Id).ToArrayAsync(ct);
    }
}
