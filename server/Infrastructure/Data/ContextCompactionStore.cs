using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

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

    public Task<SessionCompactionFacts?> ReadFactsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionCompactionFacts.AsNoTracking()
            .FirstOrDefaultAsync(f => f.AgentSessionId == sessionId, ct);

    public async Task<DateTime?> ReadNewestActivityAsync(Guid sessionId, CancellationToken ct)
    {
        var row = await db.Database.SqlQueryRaw<ActivityValue>(ActivitySql, SessionParameter(sessionId))
            .FirstOrDefaultAsync(ct);
        return row?.Value;
    }

    public Task<List<CompactionSignalRow>> ReadCompactSignalsAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .Where(t => t.Kind == TranscriptKinds.CompactBoundary
                || (t.Kind == TranscriptKinds.UserPrompt
                    && t.Text != null
                    && (EF.Functions.ILike(t.Text, "%/compact%") || EF.Functions.ILike(t.Text, "%/clear%"))))
            .OrderBy(t => t.Sequence)
            .Select(t => new CompactionSignalRow(t.Sequence, t.Kind, t.Text, t.Timestamp, t.CreatedAt))
            .ToListAsync(ct);

    public async Task<CompactionUsageRead> ReadUsageInputsAsync(Guid sessionId, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<UsageSqlRow>(UsageSql, SessionParameter(sessionId)).ToListAsync(ct);
        CompactionUsageInput? additive = null;
        CompactionUsageInput? turnSum = null;
        foreach (var row in rows)
        {
            var input = new CompactionUsageInput(
                row.Sequence, row.Kind, row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheCreationTokens,
                row.Model, row.IsApiError, row.ModelCalls, row.Timestamp);
            if (row.Which == "turnsum")
                turnSum = input;
            else
                additive = input;
        }

        return new CompactionUsageRead(additive, turnSum);
    }

    private static NpgsqlParameter SessionParameter(Guid sessionId) =>
        new("sessionId", NpgsqlDbType.Uuid) { Value = sessionId };

    // One aggregate. Empty sessions return one null. Text is not a selected column.
    private const string ActivitySql = """
        SELECT MAX(COALESCE(e."Timestamp", e."CreatedAt")) AS "Value"
        FROM "TranscriptEntries" AS e
        WHERE e."AgentSessionId" = @sessionId
        """;

    // One round trip, two winners. Queue kinds never supply fullness. Text is not a selected column.
    private static readonly string UsageSql =
        $"""
        SELECT * FROM (
            SELECT 'additive' AS "Which",
                e."Sequence", e."Kind", e."InputTokens", e."OutputTokens",
                e."CacheReadTokens", e."CacheCreationTokens", e."Model",
                e."IsApiError", e."ModelCalls", e."Timestamp"
            FROM "TranscriptEntries" AS e
            WHERE e."AgentSessionId" = @sessionId
              AND e."InputTokens" IS NOT NULL
              AND e."Kind" NOT IN ('{TranscriptKinds.QueueEnqueue}', '{TranscriptKinds.QueueDequeue}', '{TranscriptKinds.QueueRemove}')
              AND NOT (e."IsApiError" IS TRUE AND e."Kind" IN ('{TranscriptKinds.AssistantText}', '{TranscriptKinds.TurnEnd}'))
            ORDER BY e."Sequence" DESC
            LIMIT 1
        ) additive
        UNION ALL
        SELECT * FROM (
            SELECT 'turnsum' AS "Which",
                e."Sequence", e."Kind", e."InputTokens", e."OutputTokens",
                e."CacheReadTokens", e."CacheCreationTokens", e."Model",
                e."IsApiError", e."ModelCalls", e."Timestamp"
            FROM "TranscriptEntries" AS e
            WHERE e."AgentSessionId" = @sessionId
              AND e."InputTokens" IS NOT NULL
              AND e."Kind" NOT IN ('{TranscriptKinds.QueueEnqueue}', '{TranscriptKinds.QueueDequeue}', '{TranscriptKinds.QueueRemove}')
              AND (
                    e."Kind" = '{TranscriptKinds.CompactBoundary}'
                    OR (e."ModelCalls" = 1
                        AND NOT (e."IsApiError" IS TRUE AND e."Kind" IN ('{TranscriptKinds.AssistantText}', '{TranscriptKinds.TurnEnd}')))
                  )
            ORDER BY e."Timestamp" DESC NULLS LAST, e."Sequence" DESC
            LIMIT 1
        ) turnsum
        """;

    private sealed class ActivityValue
    {
        public DateTime? Value { get; set; }
    }

    private sealed class UsageSqlRow
    {
        public string Which { get; set; } = "";
        public long Sequence { get; set; }
        public string Kind { get; set; } = "";
        public int? InputTokens { get; set; }
        public int? OutputTokens { get; set; }
        public int? CacheReadTokens { get; set; }
        public int? CacheCreationTokens { get; set; }
        public string? Model { get; set; }
        public bool? IsApiError { get; set; }
        public int? ModelCalls { get; set; }
        public DateTime? Timestamp { get; set; }
    }
}
