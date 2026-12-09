using Antiphon.Server.Application.Interfaces;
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
        if (await db.AgentTaskLandNotifications.AsNoTracking().AnyAsync(n =>
            n.Kind == LandNotificationKind.TaskCompletion && n.ParentSessionId == parentSessionId
            && db.AgentTasks.Any(t => t.Id == n.TaskId && t.RootTaskId == rootTaskId), ct))
            return true;
        if (await db.SessionQueuedMessages.AsNoTracking().AnyAsync(
                m => m.AgentSessionId == parentSessionId
                    // CARD-0544 D-9: a Completion obligation's keyed row is the caller's completion note.
                    && (m.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                        n.Id == m.SourceLandNotificationId && n.Kind == LandNotificationKind.TaskCompletion))
                    && m.Origin == QueuedMessageOrigin.Delegation
                    && m.ConversationKey == $"task:{rootTaskId:N}"
                    && m.Status != QueuedMessageStatus.Canceled, ct))
            return true;

        // Sent queue rows age out; sourced tasks do not. The stamp on the task is the
        // durable idempotency evidence once the queue row is gone. A queue row without a
        // stamp is not enough on its own — CompletionNoteStamp repairs that leftover
        // before retention, and this read still treats the live row as present.
        return await db.AgentTasks.AsNoTracking().AnyAsync(
            t => t.RootTaskId == rootTaskId
                && t.ParentSessionId == parentSessionId
                && t.CompletionNoteQueuedAt != null, ct);
    }

    public Task<Guid?> FindCheckOwnerAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.StandingSpecialistOwnerId == a.Id && a.StandingSpecialistRole == AgentTaskRole.Check)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AnyAsync(r => r.AgentId == ownerId && r.Enabled, ct);

    public Task<bool> HasQualifiedCandidateAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AnyAsync(c => c.AgentId == ownerId && c.Enabled
            && c.Status == StandingSpecialistCandidateStatus.Qualified && c.QualifiedAt != null, ct);

    public Task<List<AgentTask>> ListBlockedInterpretationsAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Role == AgentTaskRole.Check
                && t.Status == AgentTaskStatus.Blocked
                && t.Result != null
                && t.Result != "")
            .ToListAsync(ct);
}
