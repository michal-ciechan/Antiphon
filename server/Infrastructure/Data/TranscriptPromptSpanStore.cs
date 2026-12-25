using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TranscriptPromptSpanStore(AppDbContext db) : ITranscriptPromptSpanStore
{
    public object? CacheIdentity => db.Database.GetConnectionString() is { } connection
        ? new DatabaseIdentity(connection)
        : null;

    private sealed record DatabaseIdentity(string Connection)
    {
        public override string ToString() => nameof(DatabaseIdentity);
    }

    public Task<AgentKind?> FindSessionKindAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => (AgentKind?)s.AgentKind).FirstOrDefaultAsync(ct);

    public Task<List<Guid>> ListRulesIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.System
                && m.RulesRefreshKey != null)
            .Select(m => m.Id).ToListAsync(ct);

    public Task<List<StoredTranscriptPrompt>> ReadRowsAsync(Guid sessionId, long? after, CancellationToken ct)
    {
        var query = db.TranscriptEntries.AsNoTracking()
            .TagWith(after.HasValue ? "prompt-span.tail" : "prompt-span.read")
            .Where(t => t.AgentSessionId == sessionId
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt));
        if (after is long anchor)
            query = query.Where(t => t.Sequence > anchor);
        return query.OrderBy(t => t.Sequence)
            .Select(t => new StoredTranscriptPrompt(t.Id, t.Sequence, t.Text, t.Timestamp, t.Kind))
            .ToListAsync(ct);
    }

    // One statement, one snapshot, no Text. A count plus one LIMIT 1 lateral per kind and
    // direction: each lateral is a one-row range of IX_TranscriptEntries_AgentSessionId_Kind_Sequence
    // (Kind IN (...) ORDER BY Sequence LIMIT 1 would scan every prompt entry; plan review A-1).
    private const string StampSelect = """
        SELECT c."Count",
               fu."Sequence" AS "FirstUserSeq", fu."Id" AS "FirstUserId",
               fq."Sequence" AS "FirstQueuedSeq", fq."Id" AS "FirstQueuedId",
               tu."Sequence" AS "TopUserSeq", tu."Id" AS "TopUserId",
               tq."Sequence" AS "TopQueuedSeq", tq."Id" AS "TopQueuedId"
        """;

    // The miss proof for the cached anchor @anchor: prompt rows at or below it, and the prompt id
    // stored at it (the unique (AgentSessionId, Sequence) index).
    private const string ProofSelect = """
        ,
               (SELECT count(*) FROM "TranscriptEntries"
                WHERE "AgentSessionId" = @session AND "Kind" IN (@user, @queued)
                  AND "Sequence" <= @anchor) AS "PrefixCount",
               (SELECT "Id" FROM "TranscriptEntries"
                WHERE "AgentSessionId" = @session AND "Kind" IN (@user, @queued)
                  AND "Sequence" = @anchor) AS "AnchorId"
        """;

    private const string StampFrom = """
        FROM (SELECT count(*) AS "Count" FROM "TranscriptEntries"
              WHERE "AgentSessionId" = @session AND "Kind" IN (@user, @queued)) AS c
        LEFT JOIN LATERAL (SELECT "Sequence", "Id" FROM "TranscriptEntries"
              WHERE "AgentSessionId" = @session AND "Kind" = @user
              ORDER BY "Sequence" ASC LIMIT 1) AS fu ON true
        LEFT JOIN LATERAL (SELECT "Sequence", "Id" FROM "TranscriptEntries"
              WHERE "AgentSessionId" = @session AND "Kind" = @queued
              ORDER BY "Sequence" ASC LIMIT 1) AS fq ON true
        LEFT JOIN LATERAL (SELECT "Sequence", "Id" FROM "TranscriptEntries"
              WHERE "AgentSessionId" = @session AND "Kind" = @user
              ORDER BY "Sequence" DESC LIMIT 1) AS tu ON true
        LEFT JOIN LATERAL (SELECT "Sequence", "Id" FROM "TranscriptEntries"
              WHERE "AgentSessionId" = @session AND "Kind" = @queued
              ORDER BY "Sequence" DESC LIMIT 1) AS tq ON true
        """;

    private const string StampSql = StampSelect + "\n" + StampFrom;
    private const string ProofSql = StampSelect + ProofSelect + "\n" + StampFrom;

    /// <summary>
    /// The live stamp (tag <c>prompt-span.stamp</c>), or with <paramref name="anchor"/> the miss
    /// proof (tag <c>prompt-span.proof</c>): the same stamp plus the prefix count and anchor id.
    /// </summary>
    public async Task<(PromptSpanStamp Stamp, long PrefixCount, Guid? AnchorId)> ReadStampAsync(
        Guid sessionId, long? anchor, CancellationToken ct)
    {
        var parameters = new List<object>
        {
            new NpgsqlParameter("session", sessionId),
            new NpgsqlParameter("user", NpgsqlDbType.Varchar) { Value = TranscriptKinds.UserPrompt },
            new NpgsqlParameter("queued", NpgsqlDbType.Varchar) { Value = TranscriptKinds.QueuedUserPrompt },
        };
        if (anchor is not long at)
        {
            var row = (await db.Database.SqlQueryRaw<StampRow>(StampSql, parameters.ToArray())
                .TagWith("prompt-span.stamp").ToListAsync(ct)).Single();
            return (Combine(row.Count, row.FirstUserSeq, row.FirstUserId, row.FirstQueuedSeq,
                row.FirstQueuedId, row.TopUserSeq, row.TopUserId, row.TopQueuedSeq, row.TopQueuedId), 0, null);
        }

        parameters.Add(new NpgsqlParameter("anchor", at));
        var proof = (await db.Database.SqlQueryRaw<ProofRow>(ProofSql, parameters.ToArray())
            .TagWith("prompt-span.proof").ToListAsync(ct)).Single();
        return (Combine(proof.Count, proof.FirstUserSeq, proof.FirstUserId, proof.FirstQueuedSeq,
                proof.FirstQueuedId, proof.TopUserSeq, proof.TopUserId, proof.TopQueuedSeq, proof.TopQueuedId),
            proof.PrefixCount, proof.AnchorId);
    }

    private sealed class StampRow
    {
        public long Count { get; set; }
        public long? FirstUserSeq { get; set; }
        public Guid? FirstUserId { get; set; }
        public long? FirstQueuedSeq { get; set; }
        public Guid? FirstQueuedId { get; set; }
        public long? TopUserSeq { get; set; }
        public Guid? TopUserId { get; set; }
        public long? TopQueuedSeq { get; set; }
        public Guid? TopQueuedId { get; set; }
    }

    private sealed class ProofRow
    {
        public long Count { get; set; }
        public long? FirstUserSeq { get; set; }
        public Guid? FirstUserId { get; set; }
        public long? FirstQueuedSeq { get; set; }
        public Guid? FirstQueuedId { get; set; }
        public long? TopUserSeq { get; set; }
        public Guid? TopUserId { get; set; }
        public long? TopQueuedSeq { get; set; }
        public Guid? TopQueuedId { get; set; }
        public long PrefixCount { get; set; }
        public Guid? AnchorId { get; set; }
    }

    /// <summary>Sequences are unique per session, so the two kinds never tie.</summary>
    private static PromptSpanStamp Combine(
        long count,
        long? firstUserSeq, Guid? firstUserId, long? firstQueuedSeq, Guid? firstQueuedId,
        long? topUserSeq, Guid? topUserId, long? topQueuedSeq, Guid? topQueuedId)
    {
        var firstId = firstQueuedSeq is null || (firstUserSeq is not null && firstUserSeq < firstQueuedSeq)
            ? firstUserId
            : firstQueuedId;
        var userIsTop = topQueuedSeq is null || (topUserSeq is not null && topUserSeq > topQueuedSeq);
        return new PromptSpanStamp(
            count, firstId, userIsTop ? topUserSeq : topQueuedSeq, userIsTop ? topUserId : topQueuedId);
    }
}
