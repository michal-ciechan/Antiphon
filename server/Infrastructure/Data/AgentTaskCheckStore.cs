using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskCheckStore(AppDbContext db) : IAgentTaskCheckStore
{
    public ISpecialistTaskStore SpecialistTasks { get; } = new SpecialistTaskStore(db);

    public ISetBasedWriter Writer { get; } = new EfSetBasedWriter(db);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<SpecialistRequest?> FindCheckRequestAsync(AgentTask task, int checkNumber, CancellationToken ct) =>
        db.SpecialistRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Purpose == SpecialistRequestPurpose.Check && r.CheckedTaskId == task.Id
                && r.CheckNumber == checkNumber, ct);

    public Task<Guid> GetRequestOwnerAsync(Guid requestId, CancellationToken ct) =>
        db.SpecialistRequests.Where(r => r.Id == requestId).Select(r => r.AgentId).SingleAsync(ct);

    public Task<Guid?> FindRunSessionAsync(Guid runId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Id == runId)
            .Select(t => t.AgentSessionId)
            .FirstOrDefaultAsync(ct);

    public Task<Guid?> FindAwaitingRecoveryAsync(Guid interpreterSession, CancellationToken ct) =>
        db.CheckCompactionRecoveries.AsNoTracking()
            .Where(r => r.State == CheckCompactionRecoveryState.AwaitingCheck
                && r.ResumeSessionId == interpreterSession)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public Task<int> TryWriteFactsSnapshotAsync(AgentTask task, string? previous, string snapshot, CancellationToken ct) =>
        Claim(task).Where(t => t.CheckFactsSnapshotJson == previous)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.CheckFactsSnapshotJson, snapshot), ct);

    public Task<string?> ReadFactsSnapshotAsync(AgentTask task, CancellationToken ct) =>
        Claim(task).Select(t => t.CheckFactsSnapshotJson).SingleOrDefaultAsync(ct);

    // The check's claim on the task: the same predicate for the write and the read-back.
    private IQueryable<AgentTask> Claim(AgentTask task) =>
        db.AgentTasks.Where(t => t.Id == task.Id && t.CheckCount == task.CheckCount
            && t.Attempt == task.Attempt && t.DispatchedAt == task.DispatchedAt
            && t.AgentSessionId == task.AgentSessionId && t.ParentSessionId == task.ParentSessionId
            && t.ReplyTo == AgentTaskReplyTo.Session);

    public async Task<AgentTaskCheckSettlementRow?> FindSettlementAsync(Guid taskId, CancellationToken ct)
    {
        var task = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Status, t.CompletedAt })
            .FirstOrDefaultAsync(ct);
        return task is null ? null : new AgentTaskCheckSettlementRow(task.Status, task.CompletedAt);
    }

    public async Task<bool> HasCompletionNoteAsync(Guid parentSessionId, Guid rootTaskId, CancellationToken ct)
    {
        var notifications = db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.Kind == LandNotificationKind.TaskCompletion && n.ParentSessionId == parentSessionId
                && db.AgentTasks.Any(t => t.Id == n.TaskId && t.RootTaskId == rootTaskId))
            .Select(n => n.Id);

        // A keyed queue row can stand alone. For a linked row only the source kind matters.
        var key = $"task:{rootTaskId:N}";
        var messages = db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == parentSessionId && m.Origin == QueuedMessageOrigin.Delegation
                && m.ConversationKey == key && m.Status != QueuedMessageStatus.Canceled
                && (m.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                    n.Id == m.SourceLandNotificationId && n.Kind == LandNotificationKind.TaskCompletion)))
            .Select(m => m.Id);

        // A sibling's stamp survives retention of the Sent queue row.
        var stamps = db.AgentTasks.AsNoTracking()
            .Where(t => t.RootTaskId == rootTaskId && t.ParentSessionId == parentSessionId
                && t.CompletionNoteQueuedAt != null)
            .Select(t => t.Id);

        return await notifications.Concat(messages).Concat(stamps)
            .TagWith("rt.check.completion-note")
            .AnyAsync(ct);
    }

    // The same three sources as above, asked per task row. Keep the two in step: the Phase 9 store tests compare them.
    public Task<List<SettledCheckTaskRow>> ListSettledWithCompletionNoteAsync(
        IReadOnlyCollection<Guid> taskIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id) && t.ParentSessionId != null
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed
                    || t.Status == AgentTaskStatus.Canceled)
                && (db.AgentTasks.Any(s => s.RootTaskId == t.RootTaskId && s.ParentSessionId == t.ParentSessionId
                        && s.CompletionNoteQueuedAt != null)
                    || db.SessionQueuedMessages.Any(m => m.AgentSessionId == t.ParentSessionId
                        && m.Origin == QueuedMessageOrigin.Delegation
                        && m.ConversationKey == "task:" + t.RootTaskId.ToString().Replace("-", "")
                        && m.Status != QueuedMessageStatus.Canceled
                        && (m.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                            n.Id == m.SourceLandNotificationId && n.Kind == LandNotificationKind.TaskCompletion)))
                    || db.AgentTaskLandNotifications.Any(n => n.Kind == LandNotificationKind.TaskCompletion
                        && n.ParentSessionId == t.ParentSessionId
                        && db.AgentTasks.Any(s => s.Id == n.TaskId && s.RootTaskId == t.RootTaskId))))
            .TagWith("rt.check.superseded")
            .Select(t => new SettledCheckTaskRow(t.Id, t.Status, t.CompletedAt))
            .ToListAsync(ct);

    public Task<Guid?> FindCheckOwnerAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(StandingSpecialistSeats.Owner)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AnyAsync(r => r.AgentId == ownerId && r.Enabled, ct);

    public Task<bool> HasQualifiedCandidateAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AnyAsync(c => c.AgentId == ownerId && c.Enabled
            && c.Status == StandingSpecialistCandidateStatus.Qualified && c.QualifiedAt != null, ct);

    public Task<List<AgentTask>> ListBlockedInterpretationsAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Role == StandingSpecialistSeats.Role
                && t.Status == AgentTaskStatus.Blocked
                && t.Result != null
                && t.Result != "")
            .ToListAsync(ct);
}
