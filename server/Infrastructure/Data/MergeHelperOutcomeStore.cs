using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class MergeHelperOutcomeStore(AppDbContext db) : IMergeHelperOutcomeStore
{
    public Task<AgentTask?> FindBlockedOwnerAsync(Guid ownerId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == ownerId
            && t.Status == AgentTaskStatus.Blocked && t.CurrentLandRequestId != null, ct);

    public Task<AgentTaskLandRequest?> FindUnresolvedRequestAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.SingleOrDefaultAsync(r => r.Id == requestId
            && r.IsPending && r.State == LandRequestState.NeedsResolution, ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddLandNotification(AgentTaskLandNotification note) => db.AgentTaskLandNotifications.Add(note);
}
