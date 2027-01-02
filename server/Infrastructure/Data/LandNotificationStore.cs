using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandNotificationStore(AppDbContext db) : ILandNotificationStore
{
    /// <summary>
    /// One fresh tracked read. A context that does not already track the note (the hosted scan's
    /// per-note scope) uses the compiled query. A caller that already tracks it keeps that instance:
    /// reloading it is the single fresh read, so a stale concurrency token is not written back.
    /// </summary>
    public async Task<AgentTaskLandNotification> LoadNoteAsync(Guid id, CancellationToken ct)
    {
        var tracked = db.AgentTaskLandNotifications.Local.FirstOrDefault(n => n.Id == id);
        if (tracked is not null)
        {
            await db.Entry(tracked).ReloadAsync(ct);
            return tracked;
        }

        return await LandNotificationReconcileQueries.NoteById(db, id, ct);
    }

    public async Task<ReceiptPrompt?> FindReceiptAsync(Guid session, AgentTaskLandNotification note, SessionQueuedMessage row,
        string expected, int tolerance, CancellationToken ct)
    {
        var prompts = LandNoteReceipt.Prompts(db.TranscriptEntries.AsNoTracking(), session, note.IsLegacy, note.Kind,
            row.LastDeliveryBaselineSequence, row.LastDeliveryStartedAt, tolerance);
        return prompts is null ? null : await LandNoteReceipt.FirstReceiptAsync(db, prompts, expected, ct);
    }

    public Task<LandSessionScan?> SessionScanByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionScanById(db, id, ct);

    public Task<SessionStatus> SessionStatusByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionStatusById(db, id, ct);

    public Task<DateTime> SessionStartedAtByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionStartedAtById(db, id, ct);

    public Task<DateTime?> SessionStartedAtOrDefaultByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionStartedAtOrDefaultById(db, id, ct);

    public Task<AgentSession?> SessionFolderByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.SessionFolderById(db, id, ct);

    // Check the source event, not the mutable result text. A retry can fail again and
    // a reply can block again. The quota block deliberately has no completion time.
    internal static IQueryable<CurrentTaskEnd> CurrentEnds(AppDbContext db, IQueryable<AgentTask> tasks) =>
        from n in db.AgentTaskLandNotifications
        join t in tasks on n.TaskId equals t.Id
        join e in db.AgentTaskEvents on n.SourceEventId equals e.Id
        where e.AgentTaskId == t.Id && (e.LoadAttempt == null || e.LoadAttempt == t.Attempt)
            && (t.CompletedAt == e.At || t.CompletedAt == null && e.Type == AgentTaskEventType.Blocked
                && t.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded)
            && (t.Status == AgentTaskStatus.Blocked && e.Type == AgentTaskEventType.Blocked
                || t.Status == AgentTaskStatus.Failed && e.Type == AgentTaskEventType.Failed
                // A land conflict and its resolution change status on the same report.
                // A reply clears CompletedAt and a retry advances the attempt.
                || e.Type == AgentTaskEventType.Completed
                    && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Blocked)
                || t.Status == AgentTaskStatus.Canceled && e.Type == AgentTaskEventType.Canceled)
        select new CurrentTaskEnd { NotificationId = n.Id, RootTaskId = t.RootTaskId, FailureReason = t.FailureReason };

    public Task<CurrentTaskEnd?> CurrentEndAsync(Guid notificationId, CancellationToken ct) =>
        CurrentEnds(db, db.AgentTasks).SingleOrDefaultAsync(e => e.NotificationId == notificationId, ct);

    public Task<Guid?> StandingSuccessorAsync(Guid sessionId, CancellationToken ct) =>
        (from previous in db.AgentSessions
         join agent in db.Agents on previous.StandingAgentId equals agent.Id
         join current in db.AgentSessions on agent.Id equals current.StandingAgentId
         where previous.Id == sessionId && current.Id != sessionId
             && (previous.Status == SessionStatus.Stopped || previous.Status == SessionStatus.Failed)
             && agent.PersistentSessionId == current.Id.ToString()
         select (Guid?)current.Id).SingleOrDefaultAsync(ct);

    public Task<bool> SameStandingAgentAsync(Guid first, Guid second, CancellationToken ct) =>
        (from one in db.AgentSessions
         join other in db.AgentSessions on one.StandingAgentId equals other.StandingAgentId
         where one.Id == first && other.Id == second && one.StandingAgentId != null
         select one.Id).AnyAsync(ct);

    public Task<Guid> RootTaskIdByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.RootTaskIdById(db, id, ct);

    public Task<SessionQueuedMessage?> MessageBySourceNotificationAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.MessageBySourceNotification(db, id, ct);

    public Task<SessionQueuedMessage> MessageByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.MessageById(db, id, ct);

    public Task<SessionQueuedMessage?> MessageOrDefaultByIdAsync(Guid id, CancellationToken ct) =>
        LandNotificationReconcileQueries.MessageOrDefaultById(db, id, ct);

    public Task<List<SpillNoteMember>> ListSpillMembersAsync(Guid session, string wire, CancellationToken ct) =>
        (from row in db.SessionQueuedMessages.AsNoTracking()
         where row.AgentSessionId == session && row.Body == wire
         join note in db.AgentTaskLandNotifications.AsNoTracking() on row.SourceLandNotificationId equals note.Id into sources
         from source in sources.DefaultIfEmpty()
         orderby row.Sequence
         select new SpillNoteMember(row, source)).ToListAsync(ct);

    public Task StampCompletionAsync(Guid taskId, string digest, DateTime at, CancellationToken ct) =>
        StampCompletionAsync(db, taskId, digest, at, ct);

    internal static Task StampCompletionAsync(AppDbContext db, Guid taskId, string? digest, DateTime queuedAt, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.Id == taskId && (t.CompletionNoteQueuedAt == null
                || t.CompletionNoteQueuedAt < t.CompletedAt && queuedAt >= t.CompletedAt))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.CompletionNoteQueuedAt, queuedAt)
                .SetProperty(t => t.CompletionNoteDigest, digest), ct);

    public Task<AgentTaskStatus?> TaskStatusAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => (AgentTaskStatus?)t.Status).SingleOrDefaultAsync(ct);

    public Task<bool?> RequestPendingAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().Where(r => r.Id == requestId)
            .Select(r => (bool?)r.IsPending).SingleOrDefaultAsync(ct);
}
