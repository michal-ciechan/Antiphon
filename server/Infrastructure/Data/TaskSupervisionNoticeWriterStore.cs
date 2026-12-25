using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public class TaskSupervisionNoticeWriterStore(AppDbContext db) : ITaskSupervisionNoticeWriterStore
{
    protected AppDbContext Db { get; } = db;

    public async Task<bool> HasFailureNoticeAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct) =>
        Db.TaskSupervisionNotices.Local.Any(n => n.TaskId == taskId && n.Attempt == attempt
                && n.SourceEventId == sourceEventId && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate)
            || await Db.TaskSupervisionNotices.AnyAsync(n => n.TaskId == taskId && n.Attempt == attempt
                && n.SourceEventId == sourceEventId && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate, ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        Db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<DateTime?> FindCeilingParentGenerationAsync(
        Guid taskId, int attempt, Guid? parentSessionId, CancellationToken ct) =>
        Db.TaskSupervisionNotices.AsNoTracking()
            .Where(n => n.TaskId == taskId && n.Attempt == attempt
                && n.Purpose == TaskSupervisionNoticePurpose.CeilingParent && n.ParentSessionId == parentSessionId)
            .OrderByDescending(n => n.CreatedAt).Select(n => n.ParentStartedAt).FirstOrDefaultAsync(ct);

    public DateTime? RuntimeActionFenceGeneration => Db.RuntimeActionTaskFence?.Generation;

    public Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, bool historical, DateTime failedAt, CancellationToken ct) =>
        Db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId && (!historical || t.Timestamp != null && t.Timestamp <= failedAt))
            .MaxAsync(t => (long?)t.Sequence, ct);

    public void Add(TaskSupervisionNotice notice) => Db.TaskSupervisionNotices.Add(notice);
}
