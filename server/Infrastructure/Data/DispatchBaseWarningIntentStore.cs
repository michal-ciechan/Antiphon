using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DispatchBaseWarningIntentStore(AppDbContext db) : IDispatchBaseWarningIntentStore
{
    public async Task<AgentTaskDispatchWarningIntent?> FindCapturedAsync(
        Guid dispatchEventId, string warningKey, CancellationToken ct) =>
        db.AgentTaskDispatchWarningIntents.Local
            .FirstOrDefault(i => i.DispatchEventId == dispatchEventId && i.WarningKey == warningKey)
        ?? await db.AgentTaskDispatchWarningIntents
            .FirstOrDefaultAsync(i => i.DispatchEventId == dispatchEventId && i.WarningKey == warningKey, ct);

    public async Task<AgentTaskDispatchWarningIntent> ReloadAsync(Guid intentId, CancellationToken ct)
    {
        var intent = await db.AgentTaskDispatchWarningIntents.SingleAsync(i => i.Id == intentId, ct);
        await db.Entry(intent).ReloadAsync(ct);
        return intent;
    }

    public Task<Guid?> FindDispatchOwnerAsync(Guid dispatchEventId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.Id == dispatchEventId)
            .Select(e => (Guid?)e.AgentTaskId).SingleOrDefaultAsync(ct);

    public Task<bool> WarningExistsAsync(Guid warningId, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.Id == warningId, ct);

    public Task<bool> NotificationExistsAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AnyAsync(n => n.Id == notificationId, ct);

    public void AddIntent(AgentTaskDispatchWarningIntent intent) => db.AgentTaskDispatchWarningIntents.Add(intent);

    public void AddProjection(AgentTaskEvent warning, AgentTaskLandNotification notification)
    {
        db.AgentTaskEvents.Add(warning);
        db.AgentTaskLandNotifications.Add(notification);
    }
}
