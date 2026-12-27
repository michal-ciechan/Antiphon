using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskSupervisionNoticeStore(AppDbContext db) : TaskSupervisionNoticeWriterStore(db), ITaskSupervisionNoticeStore
{
    public Task<List<TaskSupervisionNotice>> ListDueAsync(Guid? taskId, DateTime now, int take, CancellationToken ct)
    {
        var due = Db.TaskSupervisionNotices.Where(n =>
            n.State == TaskSupervisionNoticeState.Pending && n.NextAttemptAt <= now
            || n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate && n.ReportForwardedAt == null
                && n.ReportWatchClosedAt == null && n.State != TaskSupervisionNoticeState.Superseded
                && (n.NextReportScanAt == null || n.NextReportScanAt <= now));
        if (taskId is { } id) due = due.Where(n => n.TaskId == id);
        // Delivery and report discovery have independent clocks. Closed watches use no scan slot.
        return due.AsNoTracking().OrderBy(n => n.State == TaskSupervisionNoticeState.Pending
            ? n.NextAttemptAt : n.NextReportScanAt ?? n.CreatedAt).ThenBy(n => n.Id).Take(take).ToListAsync(ct);
    }

    public Task<List<AgentTask>> ListFailedWithoutNoticeAsync(Guid? taskId, int take, CancellationToken ct)
    {
        var missing = Db.AgentTasks.AsNoTracking().Where(t => t.Status == AgentTaskStatus.Failed
            && !Db.TaskSupervisionNotices.Any(n => n.TaskId == t.Id
                && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate)
            && Db.AgentTaskEvents.Any(e => e.AgentTaskId == t.Id && e.Type == AgentTaskEventType.Failed));
        if (taskId is { } one) missing = missing.Where(t => t.Id == one);
        return missing.OrderBy(t => t.Id).Take(take).ToListAsync(ct);
    }

    public Task<AgentTaskEvent> LatestFailedEventAsync(Guid taskId, CancellationToken ct) =>
        Db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Failed).OrderByDescending(e => e.At).FirstAsync(ct);

    public IReadOnlyList<TaskSupervisionNotice> TrackedNotices() => Db.TaskSupervisionNotices.Local.ToList();

    public Task<TaskSupervisionNotice> LoadTrackedAsync(Guid id, CancellationToken ct) =>
        Db.TaskSupervisionNotices.SingleAsync(n => n.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        Db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public async Task<bool> StandingWaitCurrentAsync(Guid agentId, Guid taskId, Guid sourceId, CancellationToken ct) =>
        (await StandingAgentWaitQuery.ListAsync(Db, agentId, ct)).Any(w => w.TaskId == taskId && w.SourceId == sourceId);

    public Task<SessionQueuedMessage?> FindNoticeMessageAsync(Guid noticeId, CancellationToken ct) =>
        Db.SessionQueuedMessages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.SourceTaskSupervisionNoticeId == noticeId, ct);

    public Task<List<TranscriptEntry>> ListPromptsAsync(Guid? recipientSessionId, long floor, DateTime since, int take,
        CancellationToken ct) =>
        Db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == recipientSessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > floor
                && t.CreatedAt >= since)
            .OrderBy(t => t.Sequence).Take(take).ToListAsync(ct);

    public Task<bool> SessionExistsAsync(Guid? sessionId, CancellationToken ct) =>
        Db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId, ct);

    public Task<bool> SessionGenerationCurrentAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        Db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.StartedAt == generation, ct);

    public Task<bool> HasNewerTaskAsync(Guid taskId, DateTime createdAt, Guid sessionId, Guid? agentId,
        CancellationToken ct) =>
        Db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id != taskId && t.CreatedAt > createdAt
            && (t.AgentSessionId == sessionId || agentId != null && t.AgentId == agentId), ct);
}
