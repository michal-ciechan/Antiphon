using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IRunnerWorktreeRetentionStore"/> over the scoped context, with the queries and the
/// CARD-1804 / CARD-1812 tick lock statements <c>RunnerWorktreeRetentionService</c> ran.
/// </summary>
public sealed class RunnerWorktreeRetentionStore(AppDbContext db) : IRunnerWorktreeRetentionStore
{
    private const string TickLockKey = RunnerWorktreeRetentionTickLock.Key;
    private const string TickLockPredicate = $"""
        held.locktype = 'advisory' AND held.granted AND held.mode = 'ExclusiveLock'
        AND held.database = (SELECT oid FROM pg_database WHERE datname = current_database())
        AND held.objsubid = 1
        AND held.classid = ((hashtextextended('{TickLockKey}', 0) >> 32) & 4294967295)::oid
        AND held.objid = (hashtextextended('{TickLockKey}', 0) & 4294967295)::oid
        """;

    private static readonly AgentTaskStatus[] Terminal = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];
    private static readonly AgentTaskStatus[] Open =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];
    private static readonly SessionStatus[] LiveSession =
        [SessionStatus.Created, SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    public async Task<bool> TryLockTickAsync()
    {
        var held = false;
        await db.Database.OpenConnectionAsync(CancellationToken.None);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT pg_try_advisory_lock(hashtextextended('{TickLockKey}', 0))";
            held = await command.ExecuteScalarAsync(CancellationToken.None) is true;
        }
        finally
        {
            if (!held)
                await db.Database.CloseConnectionAsync();
        }
        return held;
    }

    public async Task UnlockTickAsync()
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT pg_advisory_unlock(hashtextextended('{TickLockKey}', 0))";
        await command.ExecuteScalarAsync(CancellationToken.None);
    }

    public async Task<(string? BreakFailure, string? ClearFailure)> BreakTickConnectionAsync()
    {
        if (db.Database.GetDbConnection() is not NpgsqlConnection npgsql)
            return (null, null);
        string? breakFailure = null;
        string? clearFailure = null;
        try
        {
            if (npgsql.State == System.Data.ConnectionState.Open)
            {
                await using var kill = npgsql.CreateCommand();
                kill.CommandText = "SELECT pg_terminate_backend(pg_backend_pid())";
                await kill.ExecuteScalarAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) when (IsAdminShutdown(ex))
        {
            // CARD-1815 (A-2). pg_terminate_backend(pg_backend_pid()) succeeds by killing this backend, and PostgreSQL
            // reports that kill as FATAL 57P01. The exception is the break working, not a failed break.
        }
        catch (Exception ex)
        {
            breakFailure = ex.Message;
        }

        try
        {
            NpgsqlConnection.ClearPool(npgsql);
        }
        catch (Exception ex)
        {
            clearFailure = ex.Message;
        }

        return (breakFailure, clearFailure);
    }

    /// <summary>CARD-1815 (A-2). True when <paramref name="exception"/> is PostgreSQL admin shutdown (SQLSTATE 57P01).</summary>
    private static bool IsAdminShutdown(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.AdminShutdown })
                return true;
        }

        return false;
    }

    public Task CloseTickConnectionAsync() => db.Database.CloseConnectionAsync();

    public async Task<bool> TickLockHeldAsync()
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"""
            SELECT EXISTS (
                SELECT 1 FROM pg_locks AS held
                WHERE {TickLockPredicate} AND held.pid = pg_backend_pid())
            """;
        return await command.ExecuteScalarAsync(CancellationToken.None) is true;
    }

    public async Task<(int ProcessId, DateTime BackendStartedAt)?> ReadTickLockOwnerAsync(CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"""
            SELECT held.pid, activity.backend_start
            FROM pg_locks AS held JOIN pg_stat_activity AS activity ON activity.pid = held.pid
            WHERE {TickLockPredicate} AND held.pid = pg_backend_pid()
            """;
        await using var rows = await command.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) && !rows.IsDBNull(1) ? (rows.GetInt32(0), rows.GetDateTime(1)) : null;
    }

    public async Task<bool> TickLockHeldByAsync(int processId, DateTime backendStartedAt, CancellationToken ct)
    {
        // The request has its own DbContext. Check the original backend and its generation without
        // sharing a connection with the in-flight tick or granting authority to a replacement tick.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = new NpgsqlCommand($"""
                SELECT EXISTS (
                    SELECT 1 FROM pg_locks AS held JOIN pg_stat_activity AS activity ON activity.pid = held.pid
                    WHERE {TickLockPredicate} AND held.pid = @pid AND activity.backend_start = @started)
                """, (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("pid", processId);
            command.Parameters.AddWithValue("started", backendStartedAt);
            return await command.ExecuteScalarAsync(ct) is true;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public void AddRun(WorktreeResidueRun run) => db.WorktreeResidueRuns.Add(run);

    public Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct) =>
        db.WorktreeResidueRuns.SingleOrDefaultAsync(r => r.Id == runId, ct);

    public void AddCandidate(WorktreeResidueRunCandidate candidate) => db.WorktreeResidueRunCandidates.Add(candidate);

    public void AddCursor(WorktreeResidueCandidateCursor cursor) => db.WorktreeResidueCandidateCursors.Add(cursor);

    public Task<List<WorktreeResidueCandidateCursor>> ListCursorsAsync(List<string> keys, CancellationToken ct) =>
        db.WorktreeResidueCandidateCursors.Where(c => keys.Contains(c.CandidateKey)).ToListAsync(ct);

    public Task<WorktreeResidueRunCandidate?> FindReceiptAsync(Guid runId, Guid batchId, string lane, string runnerId, string path,
        CancellationToken ct) =>
        db.WorktreeResidueRunCandidates
            .Where(row => row.RunId == runId && row.OperationId == batchId && row.Lane == lane
                && row.RunnerId == runnerId && row.Path == path)
            .OrderBy(row => row.EvaluatedAt).FirstOrDefaultAsync(ct);

    public Task<AgentTask> GetTaskForUpdateAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleAsync(t => t.Id == taskId, ct);

    public void AddTaskEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public Task<List<AgentTask>> ListMirrorPopulationAsync(string runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.RunnerId == runnerId && t.RemoteWorktreePath != null)
            .OrderBy(t => t.CompletedAt).ThenBy(t => t.Id)
            .ToListAsync(ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().AnyAsync(r => r.TaskId == taskId && r.IsPending, ct);

    public Task<bool> HasUnpaidSyncDebtAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking().Where(SyncDebtRetentionPolicy.Unpaid)
            .AnyAsync(d => d.TaskId == taskId, ct);

    public Task<bool> IsPathSharedAsync(Guid taskId, string path, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id != taskId && Open.Contains(t.Status)
            && (t.RemoteWorktreePath == path || t.WorktreePath == path), ct);

    public Task<List<Guid>> ListEventSessionIdsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.AgentSessionId != null)
            .Select(e => e.AgentSessionId!.Value)
            .ToListAsync(ct);

    public Task<bool> AnyLiveSessionAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => sessionIds.Contains(s.Id) && LiveSession.Contains(s.Status), ct);

    public async Task<List<(Guid Id, Guid ConcurrencyToken)>> ListEvidenceOwnersAsync(string runnerId, DateTime cutoff,
        CancellationToken ct)
    {
        var owners = await EligibleEvidenceOwners(runnerId, cutoff)
            .OrderBy(task => task.Id).Select(task => new { task.Id, task.ConcurrencyToken }).Take(100_001).ToListAsync(ct);
        return owners.Select(owner => (owner.Id, owner.ConcurrencyToken)).ToList();
    }

    public async Task<List<(Guid Id, Guid ConcurrencyToken)>> ListDebugEvidenceOwnersAsync(string runnerId, DateTime cutoff,
        CancellationToken ct)
    {
        var owners = await EligibleDebugEvidenceOwners(runnerId, cutoff)
            .OrderBy(task => task.Id).Select(task => new { task.Id, task.ConcurrencyToken }).Take(100_001).ToListAsync(ct);
        return owners.Select(owner => (owner.Id, owner.ConcurrencyToken)).ToList();
    }

    public Task<Guid?> FindDebugEvidenceOwnerTokenAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct) =>
        EligibleDebugEvidenceOwners(runnerId, cutoff).Where(task => task.Id == taskId)
            .Select(task => (Guid?)task.ConcurrencyToken).SingleOrDefaultAsync(ct);

    public async Task<bool> InsertDebugReceiptAsync(WorktreeResidueRunCandidate receipt, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH recorded AS (
                INSERT INTO "WorktreeResidueRunCandidates"
                    ("Id", "RunId", "Lane", "Outcome", "ReasonCode", "TaskId", "Path", "Branch", "DirectoryRemoved",
                     "EvaluatedAt", "TargetId", "EndpointIdentity", "RunnerId", "OperationId")
                VALUES ({receipt.Id}, {receipt.RunId}, {receipt.Lane}, {receipt.Outcome}, {receipt.ReasonCode},
                        {receipt.TaskId}, {receipt.Path}, {receipt.Branch}, {receipt.DirectoryRemoved}, {receipt.EvaluatedAt},
                        {receipt.TargetId}, {receipt.EndpointIdentity}, {receipt.RunnerId}, {receipt.OperationId})
                ON CONFLICT ("Id") DO NOTHING
                RETURNING "RunId", "DirectoryRemoved"
            )
            UPDATE "WorktreeResidueRuns" run
            SET "Candidates" = run."Candidates" + 1,
                "Removed" = run."Removed" + CASE WHEN recorded."DirectoryRemoved" THEN 1 ELSE 0 END,
                "Deferred" = run."Deferred" + CASE WHEN recorded."DirectoryRemoved" THEN 0 ELSE 1 END
            FROM recorded WHERE run."Id" = recorded."RunId"
            """, ct) == 1;

    public Task EnsureDebugRunAsync(WorktreeResidueRun run, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WorktreeResidueRuns"
                ("Id", "Scope", "StartedAt", "FinishedAt", "Execute", "Preview", "ActionBudget", "ActionsAccepted",
                 "Candidates", "Held", "Deferred", "Queued", "Refused", "Partial", "Removed")
            VALUES ({run.Id}, {run.Scope}, {run.StartedAt}, {run.FinishedAt}, TRUE, FALSE, {run.ActionBudget}, 0,
                    0, 0, 0, 0, 0, 0, 0)
            ON CONFLICT ("Id") DO NOTHING
            """, ct);

    public Task<WorktreeResidueRunCandidate?> FindDebugReceiptAsync(Guid id, CancellationToken ct) =>
        db.WorktreeResidueRunCandidates.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);

    public Task RefreshRunAsync(WorktreeResidueRun run, CancellationToken ct) => db.Entry(run).ReloadAsync(ct);

    private IQueryable<AgentTask> EligibleDebugEvidenceOwners(string runnerId, DateTime cutoff)
    {
        var owedReports = CallerWakeStore.OwedReports(db, DateTime.MaxValue);
        return EligibleEvidenceOwners(runnerId, cutoff).Where(task => task.Role == AgentTaskRole.Debug
            && !db.AgentTasks.Any(other => other.Id != task.Id
                && other.Id.ToString().Substring(0, 8) == task.Id.ToString().Substring(0, 8))
            && (task.CardId == null || db.Cards.Any(card => card.Id == task.CardId && card.Status == CardStatus.Done))
            && !db.AgentTasks.Any(related => (related.Id == task.Id || task.CardId != null && related.CardId == task.CardId)
                && related.Status == AgentTaskStatus.Failed && related.DispatchedAt == null && related.NextCheckAt != null)
            && !owedReports.Any(owed => owed.Id == task.Id
                || task.CardId != null && owed.CardId == task.CardId)
            && !db.SessionQueuedMessages.Any(message => message.Status == QueuedMessageStatus.Pending
                && (message.Origin == QueuedMessageOrigin.Delegation || message.Origin == QueuedMessageOrigin.Check)
                && db.AgentTasks.Any(source => (source.Id == task.Id || task.CardId != null && source.CardId == task.CardId)
                    && (source.Id == message.SourceTaskId || message.SourceTaskId == null && message.Origin == QueuedMessageOrigin.Check
                        && message.ConversationKey == "check:" + source.Id.ToString().Replace("-", ""))))
            && !db.AgentTasks.Any(dependent => dependent.Id != task.Id && Open.Contains(dependent.Status)
                && (dependent.RepairSourceTaskId == task.Id || dependent.VerificationSubjectTaskId == task.Id
                    || dependent.FollowUpOfTaskId == task.Id || dependent.WorktreeBaseTaskId == task.Id
                    || dependent.RequestedWorktreeBaseTaskId == task.Id
                    || dependent.Role == AgentTaskRole.Review && dependent.VerificationSubjectTaskId == null
                       && dependent.RepairSourceTaskId == null && dependent.FollowUpOfTaskId == null
                       && dependent.WorktreeBaseTaskId == null && dependent.RequestedWorktreeBaseTaskId == null
                       && (task.CardId != null && dependent.CardId == task.CardId
                           || task.WorktreeBranch != null && (dependent.WorktreeBaseBranch == task.WorktreeBranch
                               || dependent.WorktreeBaseRef == task.WorktreeBranch || dependent.WorktreeBaseRequestedRef == task.WorktreeBranch
                               || dependent.WorktreeBranch == task.WorktreeBranch
                               || dependent.WorktreeBaseRef == "refs/heads/" + task.WorktreeBranch
                               || dependent.WorktreeBaseRequestedRef == "refs/heads/" + task.WorktreeBranch)))));
    }

    public Task<Guid?> FindEvidenceOwnerTokenAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct) =>
        EligibleEvidenceOwners(runnerId, cutoff).Where(task => task.Id == taskId)
            .Select(task => (Guid?)task.ConcurrencyToken).SingleOrDefaultAsync(ct);

    public Task<bool> IsEvidenceOwnerAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct) =>
        EligibleEvidenceOwners(runnerId, cutoff).AnyAsync(task => task.Id == taskId, ct);

    public async Task<List<(Guid Id, AgentTaskStatus Status)>> ListTasksByIdPrefixAsync(string prefix, CancellationToken ct)
    {
        var owners = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id.ToString().StartsWith(prefix))
            .Select(t => new { t.Id, t.Status })
            .Take(2)
            .ToListAsync(ct);
        return owners.Select(owner => (owner.Id, owner.Status)).ToList();
    }

    private IQueryable<AgentTask> EligibleEvidenceOwners(string runnerId, DateTime cutoff) =>
        db.AgentTasks.AsNoTracking().Where(task => task.RunnerId == runnerId
            && Terminal.Contains(task.Status) && task.CompletedAt <= cutoff
            && (task.RemoteWorkspaceSlotId == null || task.RemoteWorkspaceSlotReleasedAt != null)
            && (task.Result != null || task.ResultFilePath == null)
            && task.LandRequestedAt == null && task.LandStartedAt == null
            && !db.AgentTaskLandRequests.Any(land => land.TaskId == task.Id && land.IsPending)
            && !db.AgentTaskSyncDebts.Where(SyncDebtRetentionPolicy.Unpaid).Any(debt => debt.TaskId == task.Id)
            && !db.AgentSessions.Any(session => LiveSession.Contains(session.Status)
                && (session.Id == task.AgentSessionId || db.AgentTaskEvents.Any(evt =>
                    evt.AgentTaskId == task.Id && evt.AgentSessionId == session.Id))));
}
