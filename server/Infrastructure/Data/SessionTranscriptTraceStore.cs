using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionTranscriptTraceStore(AppDbContext db) : ISessionTranscriptTraceStore
{
    public Task<SessionTraceHeader?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new SessionTraceHeader(
                s.Id, s.DefinitionName, s.AgentKind, s.Status, s.StartedAt, s.CreatedAt, s.EndedAt, s.EffectiveModelId))
            .FirstOrDefaultAsync(ct);

    public Task<List<ReviewerTranscriptRow>> ListRowsAsync(Guid sessionId, int take, bool includeText, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderBy(t => t.Sequence)
            .Take(take)
            .Select(t => new ReviewerTranscriptRow(
                t.Sequence, t.Kind, t.Timestamp ?? t.CreatedAt, t.Uuid, t.ApiCallId, t.Model, t.StopReason,
                t.ToolName, t.ToolUseId, t.ToolIsError,
                t.Kind == TranscriptKinds.ToolCall ? t.ToolInput : null,
                t.Text == null ? 0 : t.Text.Length,
                t.Kind == TranscriptKinds.CompactBoundary ? t.Text : null,
                t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
                t.IsApiError, t.ApiErrorClass, t.ApiErrorStatus, includeText ? t.Text : null))
            .ToListAsync(ct);
}
