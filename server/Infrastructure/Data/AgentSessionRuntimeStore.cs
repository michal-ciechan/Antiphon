using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentSessionRuntimeStore"/> over the runtime's context. Each query is the
/// one <c>AgentSessionRuntime</c> ran on that context, including the session <c>FOR UPDATE</c>, the question-closure
/// lock, the activity statement and the Codex heartbeat update.
/// </summary>
public sealed class AgentSessionRuntimeStore(AppDbContext db) : IAgentSessionRuntimeStore
{
    public bool InTransaction => db.Database.CurrentTransaction is not null;

    public Task<ITransactionScope> BeginTransactionAsync(CancellationToken ct) =>
        new EfUnitOfWork(db).BeginAsync(ct, joinExisting: false);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public Task SaveAsync() => db.SaveChangesAsync();

    public void Discard() => db.ChangeTracker.Clear();

    public Task<AgentSession?> LockSessionForUpdateAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated(
            $"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""").FirstOrDefaultAsync(ct);

    public async Task LockSessionRowAsync(Guid sessionId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE
            """, ct);
    }

    public async Task SaveTrackedChangesAsync(Guid sessionId, bool lockSession, CancellationToken ct)
    {
        var unit = new EfUnitOfWork(db);
        try
        {
            if (unit.InTransaction)
            {
                await unit.SaveAsync(ct);
                return;
            }

            await using var tx = lockSession ? await unit.BeginAsync(ct, joinExisting: false) : null;
            if (lockSession)
                await LockSessionRowAsync(sessionId, CancellationToken.None);
            await unit.SaveAsync(ct);
            if (tx is not null)
                await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            throw new TrackedUpdateException(ex);
        }
    }

    public Task<SessionMentionLivenessRow?> ReadMentionLivenessAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new SessionMentionLivenessRow(s.Status, s.StartedAt, s.CardId, s.StandingAgentId))
            .FirstOrDefaultAsync(ct);

    public async Task<HashSet<Guid>> ListOpenAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) =>
        (await db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id)
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping))
            .Select(s => s.Id)
            .ToListAsync(ct)).ToHashSet();

    public Task<Agent?> FindAgentByPersistentSessionTrackedAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.PersistentSessionId == persistentSessionId, ct);

    public Task ReloadAgentAsync(Agent agent, CancellationToken ct) => db.Entry(agent).ReloadAsync(ct);

    public Task<bool> HasIncidentAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId && i.Kind == kind, ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public Task<bool> IsSessionRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public Task<RunAttempt?> LatestOpenAttemptWithCardAsync(Guid sessionId, CancellationToken ct) =>
        db.RunAttempts
            .Include(a => a.Card)
            .Where(a => a.AgentSessionId == sessionId && a.CompletedAt == null)
            .OrderByDescending(a => a.AttemptNumber)
            .ThenByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public async Task<List<TranscriptPromptText>> PromptsSinceAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId
                && e.CreatedAt >= since
                && (e.Kind == TranscriptKinds.UserPrompt || e.Kind == TranscriptKinds.QueuedUserPrompt))
            .Select(e => new TranscriptPromptText(e.Kind, e.Text))
            .ToListAsync(ct);

    public Task<Guid?> AgentIdByPersistentSessionAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == persistentSessionId)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasTranscriptIdentityAsync(Guid sessionId, string uuid, string kind, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId && t.Uuid == uuid && t.Kind == kind, ct);

    public Task<bool> HasTurnEndApiCallAsync(Guid sessionId, string apiCallId, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(
            t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd && t.ApiCallId == apiCallId, ct);

    public async Task<List<LateChannelReplyRow>> LateConfirmedRowsAsync(
        Guid sessionId, IReadOnlySet<Guid> ids, CancellationToken ct) =>
        await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id))
            .Select(m => new LateChannelReplyRow(m.Id, m.ConversationKey, m.ChannelReplySettledAt))
            .ToListAsync(ct);

    public Task<bool> HasAnyTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId, ct);

    public async Task StampCodexTokenCountAsync(Guid sessionId, DateTime normalized, CancellationToken ct)
    {
        await db.AgentSessions
            .Where(s => s.Id == sessionId && (s.CodexTokenCountAt == null || s.CodexTokenCountAt < normalized))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CodexTokenCountAt, normalized), ct);
    }

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct, string callerFile = "", string callerMember = "") =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, FallbackCaller(callerFile, callerMember)))[sessionId];

    public Task<bool> HasOpenTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(
            t => t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<SessionOwnershipRow?> ReadOwnershipAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new SessionOwnershipRow(s.StartedAt, s.Status, s.RunnerId, s.RunnerStoreId, s.RunnerCwd))
            .SingleOrDefaultAsync(ct);

    public async Task<(RuntimeRecoveryStamp Stamp, RuntimeRecoveryRow[] Tail)> ReadRecoveryTailAsync(
        Guid sessionId, CancellationToken ct)
    {
        var (stamp, observed) = await TranscriptRecoveryRead.ReadTailAsync(db, sessionId, ct);
        return (ToStamp(stamp), observed.Select(ToRecoveryRow).ToArray());
    }

    public async Task<RuntimeRecoveryFrontierCandidate[]> ReadRecoveryFrontierPageAsync(
        Guid sessionId, long beforeSequence, int limit, CancellationToken ct)
    {
        var page = await TranscriptRecoveryRead.ReadFrontierPageAsync(db, sessionId, beforeSequence, limit, ct);
        return page.Select(row => new RuntimeRecoveryFrontierCandidate(row.Id, row.Sequence, row.Kind, row.Timestamp, row.Text)).ToArray();
    }

    public Task<RuntimeRecoveryRow?> ReadRecoveryRowAsync(Guid id, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.Id == id)
            .Select(t => new RuntimeRecoveryRow(t.Id, t.Sequence, t.Kind, t.Uuid, t.ParentUuid,
                t.Timestamp, t.Role, t.Text, t.ToolName, t.ToolInput, t.ToolUseId, t.ToolIsError, t.StopReason,
                t.ApiCallId, t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens, t.IsApiError,
                t.ApiErrorClass, t.ApiErrorStatus, t.ApiErrorTimeZoneId, t.Model, t.ModelCalls, t.CreatedAt))
            .SingleOrDefaultAsync(ct);

    private static RuntimeRecoveryStamp ToStamp(TranscriptRecoveryRead.Stamp stamp) =>
        new(stamp.MaxSequence, stamp.FirstRowId, stamp.TopRowId, stamp.LongerThanTail);

    public async Task<(RuntimeRecoveryStamp Stamp, long AddedCount)> ReadAddedRecoveryAsync(
        Guid sessionId, long beforeMax, CancellationToken ct)
    {
        var added = await TranscriptRecoveryRead.ReadAddedAsync(db, sessionId, beforeMax, ct);
        return (ToStamp(added.Stamp), added.AddedCount);
    }

    public Task<SessionReceiptLaunchRow?> ReadReceiptLaunchAsync(Guid sessionId, Guid standingAgentId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId
            && s.Status == SessionStatus.Running && s.StartedAt != default
            && s.StandingAgentId == standingAgentId
            && db.Agents.Any(a => a.Id == standingAgentId && a.PersistentSessionId == sessionId.ToString("D")))
            .Select(s => new SessionReceiptLaunchRow(s.StartedAt, s.RunnerId, s.RunnerStoreId, s.RunnerCwd))
            .SingleOrDefaultAsync(ct);

    public Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<DateTime> SessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == sessionId).Select(s => s.StartedAt).SingleAsync(ct);

    public Task<AgentKind> SessionAgentKindAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == sessionId).Select(s => s.AgentKind).SingleAsync(ct);

    public Task<SessionBackend?> TryReadSessionBackendAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (SessionBackend?)s.SessionBackend)
            .FirstOrDefaultAsync(ct);

    public async Task RecordActivityAsync(Guid sessionId, DateTime now)
    {
        var streaming = (int)RunPhase.StreamingTurn;
        // The comment is the command tag. It has to be the first character, so this
        // raw string is dedented to column 0.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            -- rt.activity.write
            WITH target AS (
                SELECT "Id" FROM "RunAttempts"
                WHERE "AgentSessionId" = {sessionId}
                  AND "Phase" = {streaming}
                  AND "CompletedAt" IS NULL
                ORDER BY "AttemptNumber" DESC
                LIMIT 1
            ),
            touch_attempt AS (
                UPDATE "RunAttempts" AS attempt
                SET "LastEventAt" = {now}
                FROM target
                WHERE attempt."Id" = target."Id"
            )
            UPDATE "AgentSessions"
            SET "LastSeenAt" = {now}
            WHERE "Id" = {sessionId}
            """);
    }

    public Task<AgentSession?> SessionWithCardTrackedAsync(Guid sessionId) =>
        db.AgentSessions.Include(s => s.Card).FirstOrDefaultAsync(s => s.Id == sessionId);

    public Task<RunAttempt?> LatestAttemptForCardTrackedAsync(Guid cardId) =>
        db.RunAttempts
            .Where(a => a.CardId == cardId)
            .OrderByDescending(a => a.AttemptNumber)
            .ThenByDescending(a => a.CreatedAt)
            .FirstOrDefaultAsync();

    public async Task<int> MaxAttemptNumberAsync(Guid cardId) =>
        (await db.RunAttempts.Where(a => a.CardId == cardId).MaxAsync(a => (int?)a.AttemptNumber)) ?? 0;

    public void AddRunAttempt(RunAttempt attempt) => db.RunAttempts.Add(attempt);

    public Task<RunAttempt?> AttemptWithSessionAndCardTrackedAsync(Guid attemptId) =>
        db.RunAttempts
            .Include(a => a.AgentSession)
            .Include(a => a.Card)
            .FirstOrDefaultAsync(a => a.Id == attemptId);

    public Task<RunAttempt?> AttemptTrackedAsync(Guid attemptId) =>
        db.RunAttempts.FirstOrDefaultAsync(a => a.Id == attemptId);

    public async Task<SessionIngestPrelude> ReadIngestPreludeAsync(Guid sessionId, IReadOnlyCollection<string> uuids,
        IReadOnlyCollection<long> sequences, bool recordPrefix, long? memoPrefixMax,
        IReadOnlyCollection<string> nullUuidIdentities, CancellationToken ct)
    {
        var result = await TranscriptIngestPrelude.ReadAsync(db, sessionId, uuids, sequences, recordPrefix, memoPrefixMax,
            nullUuidIdentities, ct);
        return new SessionIngestPrelude(result.StartedAt, result.MaxSequence, result.Identities, result.Sequences,
            result.FirstRowId, result.TopRowId, result.SessionCount, result.PrefixRowId, result.PrefixCount,
            result.NullUuidIdentities);
    }

    public Task<List<string>> NullUuidIdentitiesAsync(Guid sessionId, IReadOnlyCollection<string> identities, CancellationToken ct) =>
        db.TranscriptNullUuidIdentities
            .TagWith(TranscriptIngestPrelude.IdentityTag)
            .Where(t => t.AgentSessionId == sessionId && identities.Contains(t.Identity))
            .Select(t => t.Identity)
            .ToListAsync(ct);

    public void AddNullUuidIdentity(TranscriptNullUuidIdentity identity) => db.TranscriptNullUuidIdentities.Add(identity);

    public ISessionCompactionFactsStore CompactionFacts => new SessionCompactionFactsStore(db);

    public async Task<List<(string Uuid, string Kind)>> TranscriptIdentitiesAsync(
        Guid sessionId, string[] uuids, CancellationToken ct)
    {
        var existing = await db.TranscriptEntries
            .TagWith(TranscriptIngestPrelude.IdentityTag)
            .Where(t => t.AgentSessionId == sessionId && t.Uuid != null && uuids.Contains(t.Uuid!))
            .Select(t => new { t.Uuid, t.Kind })
            .ToListAsync(ct);
        return existing.Select(x => (x.Uuid!, x.Kind)).ToList();
    }

    public void AddTranscript(TranscriptEntry row) => db.TranscriptEntries.Add(row);

    public async Task<RuntimeAdmitTask?> OpenAdmitTaskAsync(Guid sessionId, CancellationToken ct)
    {
        var task = await db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Dispatched))
            .Select(t => new { t.Id, t.Attempt }).FirstOrDefaultAsync(ct);
        return task is null ? null : new RuntimeAdmitTask(task.Id, task.Attempt);
    }

    public async Task<List<string>> SeenTurnEndApiCallsAsync(Guid sessionId, string[] apiIds, CancellationToken ct) =>
        await db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.TurnEnd && t.ApiCallId != null && apiIds.Contains(t.ApiCallId))
            .Select(t => t.ApiCallId!).ToListAsync(ct);

    public void AddRuntimeAction(SessionRuntimeAction action) => db.SessionRuntimeActions.Add(action);

    public async Task<long?> DurableTranscriptSequenceAsync(
        Guid sessionId, string? uuid, string kind, long sequence, CancellationToken ct)
    {
        var durable = await db.TranscriptEntries.AsNoTracking().FirstOrDefaultAsync(t =>
            t.AgentSessionId == sessionId && (uuid != null
                ? t.Uuid == uuid && t.Kind == kind : t.Sequence == sequence), ct);
        return durable?.Sequence;
    }

    public async Task<HashSet<string>> OpenQuestionToolUseIdsAsync(Guid sessionId, IReadOnlyCollection<string> toolUseIds)
    {
        var calls = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.ToolCall
                && t.ToolUseId != null
                && toolUseIds.Contains(t.ToolUseId))
            .Select(t => new { t.ToolUseId, t.ToolName, t.Sequence })
            .ToListAsync();
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls.Where(c => GrokQuestionTool.IsQuestionToolName(c.ToolName)))
        {
            var id = call.ToolUseId!;
            var closed = await db.TranscriptEntries.AnyAsync(t =>
                t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.ToolResult
                && t.ToolUseId == id
                && t.Sequence > call.Sequence);
            if (!closed)
                open.Add(id);
        }

        return open;
    }

    private static string FallbackCaller(string file, string member)
    {
        var name = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var source = DbCommandMetrics.TagSegment(name);
        var caller = DbCommandMetrics.TagSegment(member);
        return source[..Math.Min(source.Length, 20)] + "." + caller[..Math.Min(caller.Length, 20)];
    }

    private static RuntimeRecoveryRow ToRecoveryRow(TranscriptRecoveryRead.ObservedRow row) => new(
        row.Id, row.Sequence, row.Kind, row.Uuid, row.ParentUuid, row.Timestamp, row.Role, row.Text,
        row.ToolName, row.ToolInput, row.ToolUseId, row.ToolIsError, row.StopReason, row.ApiCallId,
        row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheCreationTokens, row.IsApiError,
        row.ApiErrorClass, row.ApiErrorStatus, row.ApiErrorTimeZoneId, row.Model, row.ModelCalls, row.CreatedAt);
}
