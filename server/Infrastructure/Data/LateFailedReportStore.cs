using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LateFailedReportStore(AppDbContext db) : ILateFailedReportStore
{
    public Task<DateTime?> FindEndedAtAsync(Guid? sessionId, DateTime? startedAt, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId
            && s.StartedAt == startedAt && s.EndedAt != null
            && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed))
            .Select(s => s.EndedAt).SingleOrDefaultAsync(ct);

    public Task<long?> MaxSessionSequenceAsync(Guid? sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence, ct);

    public Task<long?> MaxParentSequenceAsync(Guid parentSessionId, CancellationToken ct) =>
        db.TranscriptEntries
            .Where(t => t.AgentSessionId == parentSessionId).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<bool> LateParentNoticeExistsAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct) =>
        db.TaskSupervisionNotices.AnyAsync(n => n.TaskId == taskId && n.Attempt == attempt
            && n.SourceEventId == sourceEventId && n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent, ct);

    public Task<List<Guid>> ListNewerTaskIdsAsync(AgentTask task, DateTime? dispatchedAt, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id != task.Id && t.CreatedAt > dispatchedAt
                && (task.CardId != null && t.CardId == task.CardId && t.Role == task.Role
                    || t.FollowUpOfTaskId == task.Id
                    || task.WorktreeBranch != null && t.WorktreeBranch == task.WorktreeBranch))
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).Select(t => t.Id).Take(16).ToListAsync(ct);

    public Task<Guid?> FindBoardIdAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId)
            .Select(c => (Guid?)c.BoardId).SingleOrDefaultAsync(ct);

    public Task<string?> FindApiCallIdAsync(Guid? sessionId, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId && t.Sequence == sequence)
            .Select(t => t.ApiCallId).SingleAsync(ct);

    public Task<List<TranscriptEntry>> ListReportRowsAsync(Guid? sessionId, long promptSequence, string? apiCallId, long end,
        long? before, CancellationToken ct)
    {
        var query = db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId
            && t.Sequence > promptSequence && t.Kind == TranscriptKinds.AssistantText && t.Text != null);
        if (apiCallId is not null) query = query.Where(t => t.ApiCallId == apiCallId);
        else query = query.Where(t => t.Sequence < end);
        if (before is { } ceiling) query = query.Where(t => t.Sequence < ceiling);
        return query.OrderBy(t => t.Sequence).Take(257).ToListAsync(ct);
    }

    public void AddNotice(TaskSupervisionNotice notice) => db.TaskSupervisionNotices.Add(notice);
}
