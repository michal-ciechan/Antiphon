using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RemoteWorkspaceReadinessStore(AppDbContext db) : IRemoteWorkspaceReadinessStore
{
    // Read the evidence in the locking statement, before a competing dispatcher can change it.
    public Task<AgentTask?> ReadLockedTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<AgentTaskEvent?> ReadLatestSlotLeaseAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.WorkspaceSlotLeased)
            .OrderByDescending(e => e.At).FirstOrDefaultAsync(ct);

    public Task RecordPathAsync(Guid taskId, int attempt, string? runnerId, string path, bool replaceCheckout,
        string? slotId, int? slotGeneration, CancellationToken ct)
    {
        // Invalidate an operator stamp in flight even if the new store returned identical coordinates.
        var revision = Guid.NewGuid();
        return db.AgentTasks.Where(t => t.Id == taskId && t.Attempt == attempt && t.RunnerId == runnerId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(t => t.ConcurrencyToken, t => slotId != null ? revision : t.ConcurrencyToken)
                .SetProperty(t => t.WorktreePath, t => replaceCheckout ? path : t.WorktreePath)
                .SetProperty(t => t.RemoteWorktreePath, path)
                .SetProperty(t => t.RemoteWorkspaceSlotId, t => slotId ?? t.RemoteWorkspaceSlotId)
                .SetProperty(t => t.RemoteWorkspaceSlotGeneration, t => slotGeneration ?? t.RemoteWorkspaceSlotGeneration)
                .SetProperty(t => t.RemoteWorkspaceSlotReleasedAt, t => slotId != null ? null : t.RemoteWorkspaceSlotReleasedAt)
                .SetProperty(t => t.RemotePrepFailures, 0)
                .SetProperty(t => t.DispatchNotBeforeAt, (DateTime?)null), ct);
    }

    public Task<AgentTaskEvent?> ReadLatestDispatchEventAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && (e.Type == AgentTaskEventType.Held || e.Type == AgentTaskEventType.Dispatched))
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).FirstOrDefaultAsync(ct);

    public void AddEvent(AgentTaskEvent entry) => db.AgentTaskEvents.Add(entry);

    public Task<ReadyWorkspaceTask?> ReadReadyTaskAsync(Guid taskId, int attempt, string? runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId
            && t.Attempt == attempt && t.RunnerId == runnerId && t.Status == AgentTaskStatus.Queued
            && t.RemoteWorktreePath != null && t.RemoteWorktreePath != "")
            .Select(t => new ReadyWorkspaceTask(t.Id, t.RootTaskId)).SingleOrDefaultAsync(ct);
}
