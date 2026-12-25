using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionStateDeletionStore(AppDbContext db) : ISessionStateDeletionStore
{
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
