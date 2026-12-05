using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TrackerCardStatePushStore(AppDbContext db) : ITrackerCardStatePushStore
{
    public Task<Card?> FindCardForPushAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .Include(c => c.ExternalIssueRef)
            .Include(c => c.BoardColumn)
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.Revisions)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);
}
