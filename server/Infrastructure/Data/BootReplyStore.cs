using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BootReplyStore(AppDbContext db) : IBootReplyStore
{
    public const string ReplyExistsTag = "rt.boot-reply.exists";

    /// <summary>
    /// CARD-1403 S1 (D-4): the reply predicate, once, over any number of (session, clock) pairs.
    /// A row answers when it is one of the five model reply kinds, at or after its
    /// session's clock (<c>Timestamp ?? CreatedAt</c>), and not inside a Grok rules turn
    /// (<c>RulesPromptSequence &lt; Sequence &lt;= RulesTurnEndSequence</c>, open-ended while the
    /// turn has not ended). The kinds stay literal: a parameterized list hides the index filter.
    /// The limiting lateral arm keeps the lookup correlated so PostgreSQL can use both index keys.
    /// </summary>
    private const string ReplySinceSql = $"""
        SELECT p."SessionId" AS "Value"
        FROM unnest(@sessionIds, @clocks) AS p("SessionId", "Clock")
        CROSS JOIN LATERAL (
            SELECT 1
            FROM "TranscriptEntries" AS t
            WHERE t."AgentSessionId" = p."SessionId"
              AND COALESCE(t."Timestamp", t."CreatedAt") >= p."Clock"
              AND t."Kind" IN ('{TranscriptKinds.AssistantText}', '{TranscriptKinds.Thinking}',
                  '{TranscriptKinds.ToolCall}', '{TranscriptKinds.ToolResult}', '{TranscriptKinds.TurnEnd}')
              AND NOT EXISTS (
                  SELECT 1 FROM "SessionQueuedMessages" AS m
                  WHERE m."AgentSessionId" = p."SessionId" AND m."RulesRefreshKey" IS NOT NULL
                    AND m."RulesPromptSequence" IS NOT NULL AND t."Sequence" > m."RulesPromptSequence"
                    AND (m."RulesTurnEndSequence" IS NULL OR t."Sequence" <= m."RulesTurnEndSequence"))
            LIMIT 1
        ) AS reply
        """;

    public async Task<IReadOnlySet<Guid>> FindAnsweredAsync(
        IReadOnlyCollection<(Guid SessionId, DateTime Clock)> sessions, CancellationToken ct)
    {
        if (sessions.Count == 0) return new HashSet<Guid>();
        var ids = new NpgsqlParameter("sessionIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            Value = sessions.Select(s => s.SessionId).ToArray()
        };
        var clocks = new NpgsqlParameter("clocks", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
        {
            Value = sessions.Select(s => s.Clock).ToArray()
        };
        return (await db.Database.SqlQueryRaw<Guid>(ReplySinceSql, ids, clocks)
            .TagWith(ReplyExistsTag).ToListAsync(ct)).ToHashSet();
    }

    public Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId
            && (s.GrokRulesState == GrokRulesState.Pending || s.GrokRulesState == GrokRulesState.Failed), ct);

    public Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task<IReadOnlyList<BootReplyPrompt>> ReadPromptsAsync(Guid sessionId, DateTime clock, CancellationToken ct) =>
        await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && (t.Timestamp ?? t.CreatedAt) >= clock
                && (t.Kind == TranscriptKinds.UserPrompt
                    || t.Kind == TranscriptKinds.QueuedUserPrompt))
            .Where(t => t.Text == null || !t.Text.StartsWith("[antiphon-grok-rules:"))
            .OrderBy(t => t.Sequence)
            .Select(t => new BootReplyPrompt(t.Sequence, t.Kind, t.Text, t.Timestamp ?? t.CreatedAt, t.CreatedAt))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<BootReplyRow>> ReadTailAsync(Guid sessionId, long sequence, CancellationToken ct) =>
        await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > sequence)
            .OrderBy(t => t.Sequence)
            .Select(t => new BootReplyRow(t.Sequence, t.Kind))
            .ToListAsync(ct);
}
