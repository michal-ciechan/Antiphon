using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkspaceSlotReleaseStore(AppDbContext db) : IWorkspaceSlotReleaseStore
{
    public Task<List<AgentTask>> ListOwedAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.RemoteWorkspaceSlotId != null && t.RemoteWorkspaceSlotReleasedAt == null && t.RunnerId != null)
            // The operator still owns stuck rows. Keep them behind actionable work before
            // paging, using the current attempt only (WorkspaceSlotReleaseService.StuckPrefix).
            .OrderBy(t => db.AgentTaskEvents.Any(e => e.AgentTaskId == t.Id && e.Type == AgentTaskEventType.Warning
                && e.Detail != null && e.Detail.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": slot "
                    + t.RemoteWorkspaceSlotId + " generation " + (t.RemoteWorkspaceSlotGeneration ?? 0).ToString()
                    + " task attempt " + t.Attempt.ToString() + " ")))
            .ThenBy(t => t.CompletedAt)
            .Take(50)
            .ToListAsync(ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTaskStatus?> ReadStatusAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => (AgentTaskStatus?)t.Status).SingleOrDefaultAsync(ct);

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
