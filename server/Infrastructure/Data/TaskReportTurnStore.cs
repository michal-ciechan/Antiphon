using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskReportTurnStore(AppDbContext db) : ITaskReportTurnStore
{
    public ITranscriptPromptSpanStore PromptSpans { get; } = new TranscriptPromptSpanStore(db);

    public IUnitOfWork UnitOfWork { get; } = new EfUnitOfWork(db);

    public Task<List<TaskReportBoundary>> ListTurnEndsAsync(Guid sessionId, long? ceiling, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd
                && (ceiling == null || t.Sequence <= ceiling))
            .OrderByDescending(t => t.Sequence)
            .Select(t => new TaskReportBoundary(t.Sequence, t.Kind, t.StopReason, t.ApiCallId))
            .ToListAsync(ct);

    public Task<List<string>> ListResponseTextsAsync(Guid sessionId, long after, long? before, string? apiCallId,
        CancellationToken ct)
    {
        var query = db.TranscriptEntries.AsNoTracking().Where(t =>
            t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.AssistantText
            && t.Text != null
            && t.Sequence > after);
        if (before is long cap)
            query = query.Where(t => t.Sequence < cap);
        if (apiCallId is not null)
            query = query.Where(t => t.ApiCallId == apiCallId);

        return query.OrderBy(t => t.Sequence).Select(t => t.Text!).ToListAsync(ct);
    }

    public Task<List<string>> ListAssistantTextsAsync(Guid sessionId, long after, long? before, CancellationToken ct)
    {
        var texts = db.TranscriptEntries.AsNoTracking().Where(t =>
            t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.AssistantText
            && t.Text != null
            && t.Sequence > after);
        if (before is long cap)
            texts = texts.Where(t => t.Sequence < cap);
        return texts.Select(t => t.Text!).ToListAsync(ct);
    }

    public Task<List<TaskReportToolCall>> ListToolCallsAsync(Guid sessionId, long floor, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.ToolCall
                && t.ApiCallId != null
                && t.Sequence > floor)
            .Select(t => new TaskReportToolCall(t.Sequence, t.ApiCallId!))
            .ToListAsync(ct);
}
