using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #147: <c>GET /api/sessions/{id}/transcript/trace</c>, one agent session's stored transcript (the normalized
/// <c>TranscriptEntry</c> rows the runner's Claude, Codex and Grok normalizers wrote) as a trace of its own, through
/// <see cref="ReviewTraceMapper.MapAgentSession"/>. It reads what <c>GET /api/sessions/{id}/transcript</c> reads (the
/// stored rows, without first syncing from the runner), and the route admits the same callers. Content (the rows' text)
/// is exported only when asked for, redacted and capped.
/// </summary>
public sealed class SessionTranscriptTraceService(ISessionTranscriptTraceStore store, TimeProvider time)
{
    /// <summary>At most this many rows (the first, in sequence order) are read for one session trace.</summary>
    public const int MaxRows = ReviewTraceExportService.MaxSessionRows;

    public async Task<ReviewTraceDocument> ExportAsync(Guid sessionId, string? format, bool content, CancellationToken ct)
    {
        var chosen = ReviewTraceExportService.ParseFormat(format);
        var session = await store.FindSessionAsync(sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        var rows = await store.ListRowsAsync(sessionId, MaxRows + 1, content, ct);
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
