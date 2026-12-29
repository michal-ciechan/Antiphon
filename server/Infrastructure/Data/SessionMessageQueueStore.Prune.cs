using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class SessionMessageQueueStore
{
    public async Task<List<PruneRow>> ListPruneRowsAsync(Guid sessionId, CancellationToken ct) =>
        (await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
            .OrderBy(m => m.Sequence)
            .Select(m => new
            {
                m.Id, m.Sequence, m.Origin, m.CreatedAt, m.HoldUntil, m.SourceTaskId, m.FirstWithheldAt,
                Attempted = m.DeliveryAttempts != 0 || m.LastDeliveryStartedAt != null || m.SentAt != null
                    || m.DeliveryVerdict != null || m.SubmissionStartedAt != null,
                Notice = m.SourceTaskSupervisionNoticeId != null,
                Claimed = m.Origin == QueuedMessageOrigin.Supervision && m.SourceTaskSupervisionNoticeId == null
                    || m.Origin == QueuedMessageOrigin.System && m.Body.StartsWith(PruneRow.FoldLinePrefix)
                    || m.MaintenanceKind != RemoteControlMaintenanceKind.None
                    || m.RuntimeActionKey != null || m.RulesRefreshKey != null || m.PinRefreshKey != null
                    || m.ResumesPromptSequence != null || m.DeferredFromRunAttemptId != null
                    || m.ExecutionTaskId != null || m.SpecialistInputPolicyJson != null
                    || m.ReviewThreadId != null || m.CapacityWaitId != null || m.CapacityRecoveryActionKey != null
                    // Only a report about another session's task is a note. The rest is a brief or an answer to this session.
                    || m.Origin == QueuedMessageOrigin.Delegation && (m.SourceTaskId == null
                        || db.AgentTasks.Any(t => t.Id == m.SourceTaskId && t.AgentSessionId == sessionId))
                    // Two searches: with one OR the database reads every notification for every row.
                    || db.AgentTaskLandNotifications.Any(n => n.Kind == LandNotificationKind.ProviderInputWait && n.Id == m.SourceLandNotificationId)
                    || db.AgentTaskLandNotifications.Any(n => n.Kind == LandNotificationKind.ProviderInputWait && n.QueueMessageId == m.Id),
                OpenTask = m.Origin == QueuedMessageOrigin.Delegation && db.AgentTasks.Any(t => t.Id == m.SourceTaskId
                        && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed
                        && t.Status != AgentTaskStatus.Canceled)
                    // This note names its task in the header only.
                    || m.Origin == QueuedMessageOrigin.System && m.NoteHeader != null && m.NoteHeader.StartsWith(SystemNoteMarks.Task)
                        && db.AgentTasks.Any(t => t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed
                            && t.Status != AgentTaskStatus.Canceled
                            && m.NoteHeader.StartsWith(SystemNoteMarks.Task + t.Id.ToString().Substring(0, 8) + SystemNoteMarks.WaitsFor)),
                Land = db.AgentTaskLandNotifications.Where(n => n.Id == m.SourceLandNotificationId
                        && (n.Kind == LandNotificationKind.Held || n.Kind == LandNotificationKind.Aged
                            || n.Kind == LandNotificationKind.Conflict || n.Kind == LandNotificationKind.Outcome))
                    .Select(n => (PruneLand?)(db.AgentTaskLandRequests.Any(r => r.Id == n.RequestId && r.IsPending) ? PruneLand.Open
                        : n.Kind == LandNotificationKind.Outcome && db.AgentTaskEvents.Any(e =>
                            e.Id == n.SourceEventId && (e.Type == AgentTaskEventType.LandRefused
                                || e.Type == AgentTaskEventType.LandedWithResidue)) ? PruneLand.Failed
                        : PruneLand.Over)).FirstOrDefault(),
                Instructions = m.Origin == QueuedMessageOrigin.System
                    && (m.NoteHeader == IOrchestratorInstructionsStore.NoteHeader || m.Body.StartsWith(SystemNoteMarks.PolicyDrift)),
            })
            .ToListAsync(ct))
        .Select(m => new PruneRow(m.Id, m.Sequence, m.Origin, m.CreatedAt, m.HoldUntil, m.Attempted, m.Claimed, m.OpenTask,
            m.Land ?? PruneLand.None, m.Notice, m.Instructions, m.SourceTaskId, m.FirstWithheldAt))
        .ToList();

    public Task<int> CancelUntypedAsync(Guid sessionId, IReadOnlyList<Guid> ids, DateTime now, CancellationToken ct) =>
        CancelAsync(db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id)
            && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0 && m.LastDeliveryStartedAt == null
            && (m.HoldUntil == null || m.HoldUntil <= now)), now, ct);

    /// <summary>The one statement that cancels many rows.</summary>
    private static Task<int> CancelAsync(IQueryable<SessionQueuedMessage> rows, DateTime now, CancellationToken ct) =>
        rows.ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, QueuedMessageStatus.Canceled)
            .SetProperty(m => m.CanceledAt, now), ct);

    public async Task<SessionStart?> LockSessionGenerationAsync(Guid sessionId, CancellationToken ct) =>
        (await db.Database.SqlQuery<SessionStart>(
            $"""SELECT "StartedAt", "CreatedAt", "StandingAgentId" FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""").ToListAsync(ct)).SingleOrDefault();

    public Task<AuditRecord?> FindAuditAsync(Guid id, CancellationToken ct) =>
        db.AuditRecords.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    // The caller's wake has the rule for a result nobody read. A failure without a report counts too, until somebody looks.
    // The caller is the task's own: after a move to a new conversation the note is here and the task may name the old one.
    private IQueryable<AgentTask> UnreadTasks(DateTime now)
    {
        var owed = CallerWakeStore.OwedReports(db, now, null).Select(t => t.Id);
        return db.AgentTasks.AsNoTracking().Where(t =>
            (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed || t.Status == AgentTaskStatus.Canceled)
            && (owed.Contains(t.Id) || t.Status == AgentTaskStatus.Failed && (t.Result == null || t.Result == "")
                && t.LastPolledResultAt == null && t.ReadAt == null));
    }

    public Task<List<Guid>> ListUnreadTasksAsync(IReadOnlyList<Guid> taskIds, DateTime now, CancellationToken ct) =>
        UnreadTasks(now).Where(t => taskIds.Contains(t.Id))
            .OrderByDescending(t => t.CompletedAt).ThenBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);

    public Task<DateTime?> LastDeafAlertAsync(Guid sessionId, Guid? agentId, DateTime before, CancellationToken ct) =>
        db.Alerts.Where(a => (a.SessionId == sessionId || agentId != null && a.AgentId == agentId) && a.CreatedAt < before && a.DedupKey.StartsWith(DeafSession.AlertKeyPrefix))
            .MaxAsync(a => (DateTime?)a.CreatedAt, ct);

    public async Task<List<CanceledNoteDto>> ListCanceledNotesAsync(
        Guid sessionId, long since, int take, bool unread, DateTime now, CancellationToken ct)
    {
        var canceled = db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Sequence > since && m.Status == QueuedMessageStatus.Canceled);
        if (unread)
        {
            var tasks = UnreadTasks(now).Select(t => t.Id);
            canceled = canceled.Where(m => m.Origin == QueuedMessageOrigin.Delegation && tasks.Contains(m.SourceTaskId!.Value));
        }
        var rows = await canceled.OrderBy(m => m.Sequence).Take(take)
            .Select(m => new { m.Id, m.SourceTaskId, m.Sequence, m.Origin, Body = m.RemoteSpillBody ?? m.Body, m.CreatedAt, m.CanceledAt })
            .ToListAsync(ct);
        // An abandon is recorded under the message's id, a prune under its own, at the instant its messages carry.
        var ids = rows.Select(m => m.Id).ToList();
        var times = rows.Where(m => m.CanceledAt != null).Select(m => m.CanceledAt!.Value).Distinct().ToList();
        var prune = PruneRow.RecordKey(sessionId);
        var records = await db.AuditRecords.AsNoTracking()
            .Where(a => a.EventType == AuditEventType.ToolInvocation
                && (ids.Contains(a.Id) || times.Contains(a.CreatedAt) && a.Summary.StartsWith(prune)))
            .Select(a => new { a.Id, a.CreatedAt, a.Summary }).ToListAsync(ct);
        return rows.Select(m => new CanceledNoteDto(m.Id, m.Sequence, m.Origin.ToString(), m.Body, m.CreatedAt, m.CanceledAt,
            (records.FirstOrDefault(a => a.Id == m.Id)
                ?? records.FirstOrDefault(a => a.CreatedAt == m.CanceledAt && a.Summary.StartsWith(prune, StringComparison.Ordinal)))
                ?.Summary, m.SourceTaskId)).ToList();
    }
}
