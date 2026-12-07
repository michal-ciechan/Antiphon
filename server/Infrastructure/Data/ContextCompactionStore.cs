using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ContextCompactionStore(AppDbContext db) : IContextCompactionStore
{
    public async Task<List<ContextCompactionSessionRow>> ListRunningSessionsAsync(AgentKind[] kinds, CancellationToken ct) =>
        (await db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running && kinds.Contains(s.AgentKind))
            .Select(s => new { s.Id, s.EffectiveModelId, s.AgentKind })
            .ToListAsync(ct))
        .Select(s => new ContextCompactionSessionRow(s.Id, s.EffectiveModelId, s.AgentKind))
        .ToList();

    public Task<List<Agent>> ListClaimingAgentsAsync(List<string> sessionIdTexts, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && sessionIdTexts.Contains(a.PersistentSessionId))
            .ToListAsync(ct);

    public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public Task<bool> HasOpenSupervisionMessageAsync(Guid sessionId, DateTime sentCutoff, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .AnyAsync(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Supervision
                && (m.Status == QueuedMessageStatus.Pending
                    || (m.Status == QueuedMessageStatus.Sent
                        && m.SentAt != null
                        && m.SentAt >= sentCutoff)), ct);

    public async Task<List<ContextCompactionTranscriptRow>> ListTranscriptRowsAsync(Guid sessionId, CancellationToken ct) =>
        (await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .Select(t => new
            {
                t.Sequence,
                t.Kind,
                t.Text,
                t.InputTokens,
                t.OutputTokens,
                t.CacheReadTokens,
                t.CacheCreationTokens,
                t.Model,
                t.IsApiError,
                t.ModelCalls,
                t.Timestamp,
                t.CreatedAt,
            })
            .ToListAsync(ct))
        .Select(t => new ContextCompactionTranscriptRow(t.Sequence, t.Kind, t.Text, t.InputTokens, t.OutputTokens,
            t.CacheReadTokens, t.CacheCreationTokens, t.Model, t.IsApiError, t.ModelCalls, t.Timestamp, t.CreatedAt))
        .ToList();

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public Task<List<SessionQueuedMessage>> ListTimedOutSupervisionMessagesAsync(Guid sessionId, DateTime cutoff,
        CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Supervision
                && m.Status == QueuedMessageStatus.Sent
                && m.SentAt != null
                && m.SentAt < cutoff)
            .OrderBy(m => m.SentAt)
            .ToListAsync(ct);

    public async Task<bool> HasAutoCompactFailedSinceAsync(Guid sessionId, string dedupKey, DateTime sinceUtc,
        CancellationToken ct)
    {
        if (await db.AgentIncidents.AsNoTracking()
            .AnyAsync(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.AutoCompactFailed
                && i.CreatedAt >= sinceUtc, ct))
            return true;

        return await db.Alerts.AsNoTracking()
            .AnyAsync(a => a.SessionId == sessionId && a.DedupKey == dedupKey && a.CreatedAt >= sinceUtc, ct);
    }

    public Task<bool> HasManualCompactBoundaryAfterAsync(Guid sessionId, long floor, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .AnyAsync(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.CompactBoundary
                && t.Text != null
                && t.Text.Contains(TranscriptKinds.ManualCompactMarker)
                && t.Sequence > floor, ct);
}
