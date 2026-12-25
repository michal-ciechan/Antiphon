using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskLandMonitorStore(AppDbContext db) : IAgentTaskLandMonitorStore
{
    public Task<List<Guid>> ListPendingRequestIdsAsync(CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().Where(r => r.IsPending).Select(r => r.Id).ToListAsync(ct);

    public Task<AgentTaskLandRequest> LoadRequestAsync(Guid? id, CancellationToken ct) =>
        db.AgentTaskLandRequests.SingleAsync(r => r.Id == id, ct);

    public Task ReloadRequestAsync(AgentTaskLandRequest request, CancellationToken ct) => db.Entry(request).ReloadAsync(ct);

    public Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);

    public Task<AgentTaskLanding> ReadOperationAsync(Guid id, Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == id && o.TaskId == taskId, ct);

    public Task<List<LandMonitorOutcome>> ListUnconfirmedOutcomesAsync(CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().Where(n => !n.IsLegacy && n.Kind == LandNotificationKind.Outcome
            && n.ConfirmedAt == null && n.State != LandNotificationState.NotRequired && n.ErrorAt == null)
            .Select(n => new LandMonitorOutcome(n.Id, n.TaskId)).ToListAsync(ct);

    public Task<AgentTaskLandNotification> LoadOutcomeAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandNotifications.SingleAsync(n => n.Id == id, ct);

    public Task ReloadOutcomeAsync(AgentTaskLandNotification outcome, CancellationToken ct) => db.Entry(outcome).ReloadAsync(ct);

    public Task<AgentTaskEvent> ReadEventAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.Id == id, ct);

    public Task<Guid> ReadRootIdAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.Id == taskId).Select(t => t.RootTaskId).SingleAsync(ct);

    public Task<AgentTaskLandRequest?> FindRequestAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public void AddAgedNotification(AgentTaskEvent source, AgentTaskLandNotification notification)
    {
        db.AgentTaskEvents.Add(source);
        db.AgentTaskLandNotifications.Add(notification);
    }
}
