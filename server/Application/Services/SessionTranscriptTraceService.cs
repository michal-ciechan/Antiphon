using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #147: <c>GET /api/sessions/{id}/transcript/trace</c>, one agent session's stored transcript (the normalized
/// <c>TranscriptEntry</c> rows the runner's Claude, Codex and Grok normalizers wrote) as a trace of its own, through
/// <see cref="ReviewTraceMapper.MapAgentSession"/>. It reads what <c>GET /api/sessions/{id}/transcript</c> reads (the
/// stored rows, without first syncing from the runner), and the route admits the same callers. Content (the rows' text)
/// is exported only when asked for, redacted and capped.
/// </summary>
public sealed class SessionTranscriptTraceService(AppDbContext db, TimeProvider time)
{
    /// <summary>At most this many rows (the first, in sequence order) are read for one session trace.</summary>
    public const int MaxRows = ReviewTraceExportService.MaxSessionRows;

    public async Task<ReviewTraceDocument> ExportAsync(Guid sessionId, string? format, bool content, CancellationToken ct)
    {
        var chosen = ReviewTraceExportService.ParseFormat(format);
        var session = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Id, s.DefinitionName, s.AgentKind, s.Status, s.StartedAt, s.CreatedAt, s.EndedAt, s.EffectiveModelId })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        var rows = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderBy(t => t.Sequence)
            .Take(MaxRows + 1)
            .Select(t => new ReviewerTranscriptRow(
                t.Sequence, t.Kind, t.Timestamp ?? t.CreatedAt, t.Uuid, t.ApiCallId, t.Model, t.StopReason,
                t.ToolName, t.ToolUseId, t.ToolIsError,
                t.Kind == TranscriptKinds.ToolCall ? t.ToolInput : null,
                t.Text == null ? 0 : t.Text.Length,
                t.Kind == TranscriptKinds.CompactBoundary ? t.Text : null,
                t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
                t.IsApiError, t.ApiErrorClass, t.ApiErrorStatus, content ? t.Text : null))
            .ToListAsync(ct);
        var truncated = rows.Count > MaxRows;
        if (truncated)
            rows.RemoveRange(MaxRows, rows.Count - MaxRows);

        var finished = session.Status is SessionStatus.Stopped or SessionStatus.Failed;
        var start = session.StartedAt == default ? session.CreatedAt : session.StartedAt;
        if (rows.Count > 0 && rows.Min(r => r.Time) is var first && first < start)
            start = first;
        var name = string.IsNullOrWhiteSpace(session.DefinitionName) ? session.AgentKind.ToString() : session.DefinitionName;
        DateTime? end = null;
        if (finished)
            end = session.EndedAt ?? (rows.Count > 0 ? rows.Max(r => r.Time) : start);
        var trace = ReviewTraceMapper.MapAgentSession(session.Id, name, session.AgentKind, session.EffectiveModelId, finished, start,
            end, rows, truncated, time.GetUtcNow().UtcDateTime, TranscriptTraceOptions.For(content));
        return chosen == ReviewTraceExportService.Otlp
            ? new ReviewTraceDocument(ReviewTraceWriter.ToOtlpJson(trace), "application/json", $"session-{sessionId:N}.otlp.json")
            : new ReviewTraceDocument(ReviewTraceWriter.ToJsonLines(trace), "application/x-ndjson", $"session-{sessionId:N}.jsonl");
    }
}
