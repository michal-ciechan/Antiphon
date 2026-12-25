using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelBridgeStore(AppDbContext db) : IChannelBridgeStore
{
    // A transient cursor limits inspected queue rows as well as inserted incidents.
    // It wraps after the indexed range ends; durable stamps, never this hint, deduplicate.
    // (Moved unchanged from ChannelBridgeService.WithheldIncident.)
    internal const string WithheldIncidentQueuePageSql = """
        SELECT q."Id", q."FirstWithheldAt"
        FROM "SessionQueuedMessages" AS q
        WHERE q."Origin" = 1 AND q."Status" = 0
          AND q."DeliveryAttempts" = 0 AND q."LastDeliveryStartedAt" IS NULL
          AND q."LastDeliveryBaselineSequence" IS NULL AND q."DeliveryVerdict" IS NULL
          AND q."WithholdCount" > 0 AND q."FirstWithheldAt" IS NOT NULL
          AND q."FirstWithheldAt" <= @agedAt
          AND EXISTS (
              SELECT 1 FROM "ChannelInbounds" AS i
              WHERE i."QueueMessageId" = q."Id" AND i."AgentId" IS NOT NULL
                AND i."InputWithheldIncidentAt" IS NULL)
          AND EXISTS (
              SELECT 1 FROM "AgentSessions" AS s
              WHERE s."Id" = q."AgentSessionId" AND s."Status" = 2)
        """;
    internal const string WithheldIncidentQueuePageEndSql = """
        ORDER BY q."FirstWithheldAt", q."Id"
        LIMIT @pageSize
        FOR UPDATE OF q SKIP LOCKED
        """;

    // Keep the static queue predicates literal so PostgreSQL can use the partial index.
    // Both mutable ownership rows are locked in the same statement. SKIP LOCKED never
    // waits on a disposition/wake writer; those writers cannot pass our queue lock
    // between the eligibility read and the incident/stamp commit.
    internal const string WithheldIncidentCandidateSql = $"""
        SELECT i."Id" AS "InboundId", i."AgentId", q."AgentSessionId" AS "SessionId",
               i."Provider", i."ConversationId", i."NativeMessageId", q."LastWithholdReason"
        FROM "SessionQueuedMessages" AS q
        JOIN "ChannelInbounds" AS i ON i."QueueMessageId" = q."Id"
        JOIN "AgentSessions" AS s ON s."Id" = q."AgentSessionId"
        LEFT JOIN LATERAL (
            SELECT "Sequence" FROM "TranscriptEntries"
            WHERE "AgentSessionId" = s."Id" AND ({TranscriptWorkingStateQuery.EndPredicate})
            ORDER BY "Sequence" DESC LIMIT 1
        ) AS end_seq ON true
        LEFT JOIN LATERAL (
            SELECT "Timestamp" FROM "TranscriptEntries"
            WHERE "AgentSessionId" = s."Id" AND ({TranscriptWorkingStateQuery.EndPredicate})
              AND "Timestamp" IS NOT NULL
            ORDER BY "Timestamp" DESC LIMIT 1
        ) AS end_ts ON true
        WHERE q."Id" = ANY(@queueIds)
          AND q."Origin" = 1 AND q."Status" = 0
          AND q."DeliveryAttempts" = 0 AND q."LastDeliveryStartedAt" IS NULL
          AND q."LastDeliveryBaselineSequence" IS NULL AND q."DeliveryVerdict" IS NULL
          AND q."WithholdCount" > 0 AND q."FirstWithheldAt" IS NOT NULL
          AND q."FirstWithheldAt" <= @agedAt
          AND i."AgentId" IS NOT NULL AND i."InputWithheldIncidentAt" IS NULL
          AND i."ContinuityHoldIncidentAt" IS NULL AND i."SuspensionHoldIncidentAt" IS NULL
          AND i."LivenessHoldIncidentAt" IS NULL AND s."Status" = 2
          AND NOT EXISTS (
              SELECT 1 FROM "AgentSupervisionStates" AS h WHERE h."AgentId" = i."AgentId"
                AND (h."Suspended" OR h."ContinuityHeldAt" IS NOT NULL
                     OR h."LivenessLatchedAt" IS NOT NULL OR h."ActiveCompactionRecoveryId" IS NOT NULL
                     OR h."HerdrFailureHeldAt" IS NOT NULL))
          AND NOT EXISTS (
              SELECT 1 FROM "TranscriptEntries" AS a
              WHERE a."AgentSessionId" = s."Id" AND {TranscriptWorkingStateQuery.ActivityPredicate}
                AND (end_seq."Sequence" IS NULL OR (
                    a."Sequence" > end_seq."Sequence"
                    AND (a."Timestamp" IS NULL OR end_ts."Timestamp" IS NULL
                         OR a."Timestamp" >= end_ts."Timestamp"))))
        ORDER BY q."FirstWithheldAt", q."Id", i."Id"
        LIMIT @pageSize
        FOR UPDATE OF q, i SKIP LOCKED
        """;

    public IUnitOfWork Work { get; } = new EfUnitOfWork(db);

    private IQueryable<ChannelInbound> Pending() => db.ChannelInbounds.AsNoTracking()
        .Where(i => i.AgentId != null && i.QueueMessageId == null && i.EnvelopeJson != null);

    // ---- inbound journal ---------------------------------------------------------------------------------------

    public Task<ChannelInbound?> FindInboundByNativeIdAsync(string provider, string conversationId, string nativeMessageId,
        CancellationToken ct) =>
        db.ChannelInbounds.AsNoTracking().FirstOrDefaultAsync(i =>
            i.Provider == provider && i.ConversationId == conversationId
            && i.NativeMessageId == nativeMessageId, ct);

    public Task<ChannelInbound?> FindInboundAsync(Guid inboundId, CancellationToken ct) =>
        db.ChannelInbounds.AsNoTracking().SingleOrDefaultAsync(i => i.Id == inboundId, ct);

    public void AddInbound(ChannelInbound inbound) => db.ChannelInbounds.Add(inbound);

    public async Task<List<ChannelInboundHeadRow>> ListPendingHeadsAsync(long? afterHead, CancellationToken ct)
    {
        // Page agent heads, not raw rows: 64 messages for one stalled agent must
        // still leave room to select a later healthy recipient in this pass.
        var heads = Pending().GroupBy(i => i.AgentId!.Value)
            .Select(group => new { AgentId = group.Key, Head = group.Min(i => i.AcceptanceSequence) });
        if (afterHead is long after)
            heads = heads.Where(head => head.Head > after);
        var page = await heads.OrderBy(head => head.Head).Take(64).ToListAsync(ct);
        return page.Select(head => new ChannelInboundHeadRow(head.AgentId, head.Head)).ToList();
    }

    public async Task<List<ChannelInboundMemberRow>> ListPendingMembersAsync(Guid agentId, long? afterSequence,
        CancellationToken ct)
    {
        var members = afterSequence is long after
            ? Pending().Where(i => i.AgentId == agentId && i.AcceptanceSequence > after)
            : Pending().Where(i => i.AgentId == agentId);
        var page = await members.OrderBy(i => i.AcceptanceSequence).Take(64)
            .Select(i => new { i.Id, i.AcceptanceSequence }).ToListAsync(ct);
        return page.Select(i => new ChannelInboundMemberRow(i.Id, i.AcceptanceSequence)).ToList();
    }

    public Task<List<Guid>> ListOwnedRunningSessionIdsAsync(CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(q => q.SourceChannelInboundId != null
                && q.Status == QueuedMessageStatus.Pending
                && q.AgentSession.Status == SessionStatus.Running)
            .OrderBy(q => q.CreatedAt).Take(64)
            .Select(q => q.AgentSessionId).Distinct().ToListAsync(ct);

    public Task<ChannelInbound?> FindOldestStalledInboundAsync(DateTime cutoff, CancellationToken ct) =>
        db.ChannelInbounds.AsNoTracking()
            .Where(i => i.AgentId != null && i.QueueMessageId == null && i.EnvelopeJson != null
                && i.AcceptedAt <= cutoff)
            .OrderBy(i => i.AcceptanceSequence).FirstOrDefaultAsync(ct);

    public Task<List<ChannelInbound>> ListDeliverableAsync(Guid agentId, IReadOnlyList<Guid> inboundIds,
        CancellationToken ct) =>
        db.ChannelInbounds.AsNoTracking()
            .Where(i => inboundIds.Contains(i.Id) && i.AgentId == agentId
                && i.EnvelopeJson != null && i.QueueMessageId == null && i.ChatChannelId != null)
            .OrderBy(i => i.AcceptanceSequence).ToListAsync(ct);

    public Task<List<ChannelInbound>> ListOldestDeliverableAsync(Guid agentId, CancellationToken ct) =>
        db.ChannelInbounds.AsNoTracking()
            .Where(i => i.AgentId == agentId && i.EnvelopeJson != null
                && i.QueueMessageId == null && i.ChatChannelId != null)
            .OrderBy(i => i.AcceptanceSequence).Take(64).ToListAsync(ct);

    public Task<ChannelInbound> LockInboundAsync(Guid inboundId, CancellationToken ct) =>
        db.ChannelInbounds.FromSqlInterpolated(
            $"SELECT * FROM \"ChannelInbounds\" WHERE \"Id\" = {inboundId} FOR UPDATE").SingleAsync(ct);

    public Task<Guid> GetInboundIdByNativeIdAsync(string provider, string conversationId, string nativeMessageId) =>
        db.ChannelInbounds.AsNoTracking()
            .Where(i => i.Provider == provider
                && i.ConversationId == conversationId
                && i.NativeMessageId == nativeMessageId)
            .Select(i => i.Id).SingleAsync();

    public Task<Guid?> GetQueueMessageIdAsync(Guid inboundId) =>
        db.ChannelInbounds.AsNoTracking()
            .Where(i => i.Id == inboundId).Select(i => i.QueueMessageId).SingleAsync();

    // ---- wake claim --------------------------------------------------------------------------------------------

    public async Task<IAsyncDisposable?> TryClaimAgentWakeAsync(Guid agentId, CancellationToken ct) =>
        await AgentWakeClaim.TryAcquireAsync(db, agentId, ct);

    /// <summary>Moved unchanged from <c>ChannelBridgeService.AgentWakeClaim</c>.</summary>
    private sealed class AgentWakeClaim(AppDbContext db, long key) : IAsyncDisposable
    {
        public static async Task<AgentWakeClaim?> TryAcquireAsync(AppDbContext db, Guid agentId, CancellationToken ct)
        {
            var key = BitConverter.ToInt64(agentId.ToByteArray(), 0);
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT pg_try_advisory_lock(@key)";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "key";
                parameter.Value = key;
                command.Parameters.Add(parameter);
                if (await command.ExecuteScalarAsync(ct) is true)
                    return new AgentWakeClaim(db, key);
                await db.Database.CloseConnectionAsync();
                return null;
            }
            catch
            {
                await db.Database.CloseConnectionAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT pg_advisory_unlock(@key)";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "key";
            parameter.Value = key;
            command.Parameters.Add(parameter);
            try { await command.ExecuteScalarAsync(); }
            finally { await db.Database.CloseConnectionAsync(); }
        }
    }

    // ---- catalog, agents, supervision, sessions and incidents --------------------------------------------------

    public Task<ChatChannel> GetChannelAsync(Guid? channelId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().SingleAsync(c => c.Id == channelId, ct);

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<string?> FindAgentWorkingDirectoryAsync(Guid agentId) =>
        db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => a.WorkingDirectory)
            .FirstOrDefaultAsync();

    public Task<AgentSupervisionState?> FindSupervisionAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.AgentId == agentId, ct);

    public Task<DateTime?> FindHerdrFailureHeldAtAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking()
            .Where(s => s.AgentId == agentId).Select(s => s.HerdrFailureHeldAt).FirstOrDefaultAsync(ct);

    public Task<SessionStatus?> FindSessionStatusAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => s.Id == sessionId)
            .Select(s => (SessionStatus?)s.Status)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasReplyLostIncidentSinceAsync(Guid agentId, string failureReason, DateTime since,
        CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.AgentId == agentId
                && i.Kind == AgentIncidentKind.ChannelReplyLost
                && i.FailureReason == failureReason
                && i.CreatedAt >= since, ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    // ---- withheld-input incidents ------------------------------------------------------------------------------

    public Task SetWithheldScanTimeoutsAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            "SET LOCAL lock_timeout = '100ms'; SET LOCAL statement_timeout = '2s'", ct);

    public async Task<List<ChannelWithheldQueueHeadRow>> ListWithheldQueuePageAsync(DateTime agedAt, int pageSize,
        DateTime? after, Guid afterId, CancellationToken ct)
    {
        var pageSql = WithheldIncidentQueuePageSql;
        var pageParameters = new List<object>
        {
            new NpgsqlParameter("agedAt", agedAt),
            new NpgsqlParameter("pageSize", pageSize),
        };
        if (after is DateTime cursor)
        {
            pageSql += "\nAND (q.\"FirstWithheldAt\", q.\"Id\") > (@after, @afterId)";
            pageParameters.Add(new NpgsqlParameter("after", cursor));
            pageParameters.Add(new NpgsqlParameter("afterId", afterId));
        }
        var page = await db.Database.SqlQueryRaw<WithheldQueueHead>(
            pageSql + "\n" + WithheldIncidentQueuePageEndSql, pageParameters.ToArray()).ToListAsync(ct);
        return page.Select(q => new ChannelWithheldQueueHeadRow(q.Id, q.FirstWithheldAt)).ToList();
    }

    public async Task<List<ChannelWithheldCandidateRow>> ListWithheldCandidatesAsync(DateTime agedAt, int pageSize,
        Guid[] queueIds, CancellationToken ct)
    {
        var candidates = await db.Database.SqlQueryRaw<WithheldIncidentCandidate>(
            WithheldIncidentCandidateSql, new NpgsqlParameter("agedAt", agedAt),
            new NpgsqlParameter("pageSize", pageSize),
            new NpgsqlParameter("queueIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
            { Value = queueIds }).ToListAsync(ct);
        return candidates.Select(c => new ChannelWithheldCandidateRow(c.InboundId, c.AgentId, c.SessionId, c.Provider,
            c.ConversationId, c.NativeMessageId, c.LastWithholdReason)).ToList();
    }

    public Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(Guid[] sessionIds, string caller,
        CancellationToken ct) =>
        TranscriptWorkingStateQuery.ReadAsync(db, sessionIds, ct, caller);

    public Task StampInputWithheldIncidentAsync(Guid[] inboundIds, DateTime now, CancellationToken ct) =>
        db.ChannelInbounds.Where(i => inboundIds.Contains(i.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.InputWithheldIncidentAt, now), ct);

    public Task InsertWithheldScanFailureIncidentAsync(Guid id, int kind, int severity, string message, DateTime now,
        CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentIncidents" ("Id", "Kind", "Severity", "FailureReason", "Message", "CreatedAt")
            VALUES ({id}, {kind}, {severity}, {"ChannelWithheldScanFailed"}, {message}, {now})
            ON CONFLICT ("Id") DO NOTHING
            """, ct);

    private sealed class WithheldQueueHead
    {
        public Guid Id { get; set; }
        public DateTime FirstWithheldAt { get; set; }
    }

    private sealed class WithheldIncidentCandidate
    {
        public Guid InboundId { get; set; }
        public Guid AgentId { get; set; }
        public Guid SessionId { get; set; }
        public string Provider { get; set; } = "";
        public string ConversationId { get; set; } = "";
        public string NativeMessageId { get; set; } = "";
        public string? LastWithholdReason { get; set; }
    }
}
