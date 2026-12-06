using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandNoteExpirySweepStore(AppDbContext db) : ILandNoteExpirySweepStore
{
    public Task<List<Guid>> ListOpenAgedNoteIdsAsync(DateTime cutoff, Guid? after, CancellationToken ct)
    {
        var query = db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => (n.State == LandNotificationState.AwaitingReceipt || n.State == LandNotificationState.DestinationUnavailable)
                && n.CreatedAt <= cutoff);
        if (after is Guid cursor) query = query.Where(n => n.Id.CompareTo(cursor) > 0);
        return query.OrderBy(n => n.Id).Select(n => n.Id).Take(ILandNoteExpirySweepStore.PageSize).ToListAsync(ct);
    }
}
