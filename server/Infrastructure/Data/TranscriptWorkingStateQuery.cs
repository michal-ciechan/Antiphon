using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>Indexed, statement-snapshot working state over persisted transcript rows.</summary>
internal static class TranscriptWorkingStateQuery
{
    // Trusted classification literals must stay literal in SQL: a generic prepared plan cannot
    // prove a parameterized predicate implies the partial-index filter. Migrations freeze their
    // own historical copies. Keep server/client/in-memory classification semantics in sync.
    // Explicit "\n" joins, not a raw multi-line literal: this string is an index filter in the EF
    // model, and a raw literal picks up the checkout's line endings (CRLF on Windows), which makes
    // the model differ from the LF snapshot and fails startup with PendingModelChangesWarning.
    internal const string EndPredicate =
        "\"Kind\" IN ('TurnEnd', 'SessionRestartBoundary')\n" +
        "OR (\"Kind\" = 'CompactBoundary' AND \"Text\" IS NOT NULL AND strpos(\"Text\", '(manual)') > 0)\n" +
        "OR (\"Kind\" = 'UserPrompt' AND \"Text\" IS NOT NULL AND \"Text\" LIKE '[Request interrupted%')";

    internal const string ActivityPredicate = """
        a."Kind" NOT IN ('TurnEnd', 'TurnTitle', 'SessionRestartBoundary', 'QueuedUserPrompt',
                        'QueueEnqueue', 'QueueDequeue', 'QueueRemove', 'CompactBoundary')
        AND (a."Kind" <> 'UserPrompt' OR a."Text" IS NULL OR
            (a."Text" NOT LIKE '<command-name>%'
             AND a."Text" NOT LIKE '<local-command-stdout>%'
             AND a."Text" NOT LIKE 'This session is being continued from a previous conversation%'
             AND a."Text" NOT LIKE '[Request interrupted%'
             AND NOT ((a."Text" LIKE '<system-reminder>%'
                       OR a."Text" LIKE '<artifact-content-authored-by-others/>%')
                      AND strpos(a."Text", 'This session is being continued from a previous conversation') BETWEEN 2 AND 513)))
        """;

    // With almost all history in one session, an unordered EXISTS can scan the entire
    // transcript for an idle caller. Seek the newest qualifying row in the sequence index.
    private const string Sql = $"""
        SELECT s."SessionId",
            CASE WHEN end_seq."Sequence" IS NULL THEN (
                SELECT 1 FROM "TranscriptEntries" AS a
                WHERE a."AgentSessionId" = s."SessionId" AND {ActivityPredicate}
                ORDER BY a."Sequence" DESC LIMIT 1
            ) ELSE (
                SELECT 1 FROM "TranscriptEntries" AS a
                WHERE a."AgentSessionId" = s."SessionId"
                  AND a."Sequence" > end_seq."Sequence"
                  AND (a."Timestamp" IS NULL OR end_ts."Timestamp" IS NULL
                       OR a."Timestamp" >= end_ts."Timestamp")
                  AND {ActivityPredicate}
                ORDER BY a."Sequence" DESC LIMIT 1
            ) END IS NOT NULL AS "Working"
        FROM unnest(@sessionIds) AS s("SessionId")
        LEFT JOIN LATERAL (
            SELECT t."Sequence" FROM "TranscriptEntries" AS t
            WHERE t."AgentSessionId" = s."SessionId" AND ({EndPredicate})
            ORDER BY t."Sequence" DESC LIMIT 1
        ) AS end_seq ON true
        LEFT JOIN LATERAL (
            SELECT t."Timestamp" FROM "TranscriptEntries" AS t
            WHERE t."AgentSessionId" = s."SessionId" AND ({EndPredicate})
                AND t."Timestamp" IS NOT NULL
            ORDER BY t."Timestamp" DESC LIMIT 1
        ) AS end_ts ON true
        """;

    /// <param name="caller">
    /// CARD-1403 S0: an optional call-site suffix, so the tag becomes
    /// <c>session-state.fallback.&lt;caller&gt;</c>; prefix counters still see every fallback read.
    /// </param>
    internal static async Task<IReadOnlyDictionary<Guid, bool>> ReadAsync(
        AppDbContext db, IReadOnlyCollection<Guid> sessionIds, CancellationToken ct, string? caller = null)
    {
        if (sessionIds.Count == 0) return new Dictionary<Guid, bool>();

        // Sequence and timestamp are independent end maxima. The activity probe must apply
        // BOTH tests to one row: stale catch-up can arrive above an end in stored sequence.
        // Null timestamps cannot prove stale. Empty transcripts stay idle, regardless of status.
        var ids = new NpgsqlParameter("sessionIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            Value = sessionIds.ToArray()
        };
        var tag = caller is null ? "session-state.fallback" : "session-state.fallback." + caller;
        var rows = await db.Database.SqlQueryRaw<WorkingStateRow>(Sql, ids).TagWith(tag).ToListAsync(ct);
        // Deliberately retain ToDictionary's rejection of duplicate requested IDs.
        return rows.ToDictionary(row => row.SessionId, row => row.Working);
    }

    private sealed class WorkingStateRow
    {
        public Guid SessionId { get; set; }
        public bool Working { get; set; }
    }
}
