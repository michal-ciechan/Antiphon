using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkspaceSlotReleaseStore(AppDbContext db) : IWorkspaceSlotReleaseStore
{
    // The preparation uniquely identifies the committed runner/store pair. The task and
    // attempt can survive a drain redirect, and both runners can issue ws-01 generation 1.
    // Keep paging, counting and operator proof on the same key, even for pre-binding rows.
    private IQueryable<Release> Owed =>
        from t in db.AgentTasks
        where t.RemoteWorkspaceSlotId != null && t.RemoteWorkspaceSlotReleasedAt == null && t.RunnerId != null
        let preparation = db.TaskWorktreeMirrorBindings
            .Where(b => b.TaskId == t.Id && b.Attempt == t.Attempt && b.RunnerId == t.RunnerId)
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id)
            .Select(b => b.PreparationId.ToString()).FirstOrDefault()
        let attempt = "slot " + t.RemoteWorkspaceSlotId + " generation " + (t.RemoteWorkspaceSlotGeneration ?? 0).ToString()
            + " task attempt " + t.Attempt.ToString()
        let key = attempt + " on runner '" + t.RunnerId + "' preparation " + (preparation ?? "legacy") + " "
        select new Release
        {
            Task = t,
            Key = key,
            Stuck = t.Events.Any(e => e.Type == AgentTaskEventType.Warning
                && (e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": " + key)
                    || preparation == null && e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": "
                        + attempt + " is unknown to runner '" + t.RunnerId + "' "))),
        };

    private sealed class Release
    {
        public required AgentTask Task { get; init; }
        public required string Key { get; init; }
        public bool Stuck { get; init; }
    }

    public Task<List<AgentTask>> ListOwedAsync(CancellationToken ct) =>
        Owed.OrderBy(r => r.Stuck)
            .ThenBy(r => r.Task.CompletedAt)
            .Take(50)
            .Select(r => r.Task)
            .ToListAsync(ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => (AgentTaskStatus?)t.Status).SingleOrDefaultAsync(ct);

    public Task<SlotReleaseHistory?> ReadHistoryAsync(AgentTask task, CancellationToken ct) =>
        Owed.Where(r => r.Task.Id == task.Id && r.Task.Attempt == task.Attempt && r.Task.RunnerId == task.RunnerId
                && r.Task.RemoteWorkspaceSlotId == task.RemoteWorkspaceSlotId
                && r.Task.RemoteWorkspaceSlotGeneration == task.RemoteWorkspaceSlotGeneration)
            .Select(r => new SlotReleaseHistory(r.Key, r.Task.Events.Count(e => e.Type == AgentTaskEventType.Warning
                && e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseUnknown + ": " + r.Key)), r.Stuck))
            .SingleOrDefaultAsync(ct);

    public Task<int> CountWarningsAsync(Guid taskId, string prefix, CancellationToken ct) =>
        Warnings(taskId, prefix).CountAsync(ct);

    public Task<bool> HasWarningAsync(Guid taskId, string prefix, CancellationToken ct) =>
        Warnings(taskId, prefix).AnyAsync(ct);

    private IQueryable<AgentTaskEvent> Warnings(Guid taskId, string prefix) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Warning && e.Detail != null && e.Detail.StartsWith(prefix));

    // A failed launch may still own the working directory until its deferred generation kill settles.
    public Task<bool> SessionHoldsSeatAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed)
            .Select(s => s.Id)
            .Concat(RunnerSlotStore.PendingIntents(db)
                .Where(i => i.SessionId == sessionId && i.FailureReason!.StartsWith(RunnerSlotIntentMarkers.KillGeneration))
                .Select(i => i.Id))
            .AnyAsync(ct);

    public Task<List<OpenSyncDebt>> ListOpenDebtsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking().Where(d => d.TaskId == taskId
                && (d.State == AgentTaskSyncDebtState.Pending || d.State == AgentTaskSyncDebtState.Held))
            .Select(d => new OpenSyncDebt(d.State, d.ReasonCode)).ToListAsync(ct);

    public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.FollowUpOfTaskId == taskId && statuses.Contains(t.Status), ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
