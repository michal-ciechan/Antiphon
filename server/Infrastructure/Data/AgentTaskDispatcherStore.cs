using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentTaskDispatcherStore"/> over the scoped context. Re-exported ports are
/// the scoped registrations, so a task, session, reply or queue query stays the one those stores already run.
/// </summary>
public sealed partial class AgentTaskDispatcherStore(
    AppDbContext db,
    IAgentTaskStore tasks,
    IAgentSessionStore sessions,
    IAgentTaskReplyStore replies,
    ISessionMessageQueueStore queue,
    IUnitOfWork unitOfWork,
    IRowLocks rowLocks,
    IAdvisoryLocks advisoryLocks,
    ISetBasedWriter setBased,
    ITaskDeadlineStore deadlines,
    ITaskProgressStore progress,
    IAgentTaskCheckStore checks,
    IAgentBundleAttachmentStore bundles,
    ICardSiblingInventoryStore siblingInventory,
    IBootPromptDeliveryHistoryStore bootPrompts,
    IWorkspaceSlotReleaseStore workspaceSlots,
    IDelegateBindRefusalRecoveryStore bindRefusals) : IAgentTaskDispatcherStore
{
    public IAgentTaskStore Tasks { get; } = tasks;

    public IAgentSessionStore Sessions { get; } = sessions;

    public IAgentTaskReplyStore Replies { get; } = replies;

    public ILandNotificationStore LandNotifications { get; } = new LandNotificationStore(db);

    public ISessionMessageQueueStore Queue { get; } = queue;

    public IUnitOfWork UnitOfWork { get; } = unitOfWork;

    public IRowLocks RowLocks { get; } = rowLocks;

    public IAdvisoryLocks AdvisoryLocks { get; } = advisoryLocks;

    public ISetBasedWriter SetBased { get; } = setBased;

    public ITaskDeadlineStore Deadlines { get; } = deadlines;

    public ITaskProgressStore Progress { get; } = progress;

    public IAgentTaskCheckStore Checks { get; } = checks;

    public IAgentBundleAttachmentStore Bundles { get; } = bundles;

    public ICardSiblingInventoryStore SiblingInventory { get; } = siblingInventory;

    public IBootPromptDeliveryHistoryStore BootPrompts { get; } = bootPrompts;

    public IWorkspaceSlotReleaseStore WorkspaceSlots { get; } = workspaceSlots;

    public IDelegateBindRefusalRecoveryStore BindRefusals { get; } = bindRefusals;

    public object PersistenceIdentity => db;

    public int? CommandTimeout
    {
        get => db.Database.GetCommandTimeout();
        set => db.Database.SetCommandTimeout(value);
    }

    public bool InTransaction => UnitOfWork.InTransaction;

    public Task SaveAsync(CancellationToken ct) => UnitOfWork.SaveAsync(ct);

    public Task<ITransactionScope> BeginAsync(CancellationToken ct) =>
        UnitOfWork.BeginAsync(ct, joinExisting: false);

    public void Discard() => UnitOfWork.Discard();

    public void Add(object entity) => db.Add(entity);

    public void Remove(object entity) => db.Remove(entity);

    public void Attach(object entity) => db.Attach(entity);

    public void AttachIfDetached(object entity)
    {
        if (db.Entry(entity).State == EntityState.Detached)
            db.Attach(entity);
    }

    public void Detach(object entity) => db.Entry(entity).State = EntityState.Detached;

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public bool IsDetached(object entity) => db.Entry(entity).State == EntityState.Detached;

    public HashSet<object> CaptureAddedEntities() =>
        db.ChangeTracker.Entries()
            .Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity)
            .ToHashSet();

    public object[] TrackedClaimReloadEntities() =>
        db.ChangeTracker.Entries()
            .Where(e => e.State != EntityState.Added && e.Entity is AgentTask or Agent or AgentSession)
            .Select(e => e.Entity)
            .ToArray();

    private void DetachAddedExcept(IReadOnlySet<object> keep)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (entry.State == EntityState.Added && !keep.Contains(entry.Entity))
                entry.State = EntityState.Detached;
        }
    }

    public async Task DiscardUncommittedHoldAsync(object task, HashSet<object> addedBefore)
    {
        DetachAddedExcept(addedBefore);
        if (IsDetached(task))
            return;
        try
        {
            await ReloadAsync(task, CancellationToken.None);
        }
        catch (Exception)
        {
            Detach(task);
        }
    }

    public Task CommitCurrentAsync(CancellationToken ct) =>
        db.Database.CurrentTransaction!.CommitAsync(ct);

    public Task RollbackCurrentAsync(CancellationToken ct) =>
        db.Database.CurrentTransaction!.RollbackAsync(ct);

    public ValueTask DisposeCurrentAsync() =>
        db.Database.CurrentTransaction!.DisposeAsync();

    public Task ExecuteSqlAsync(FormattableString sql, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(sql, ct);

    public Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerMemberName] string callerMember = "") =>
        SessionMessageQueueStore.IsWorkingAsync(db, sessionId, ct, callerFile, callerMember);

    public Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerMemberName] string callerMember = "") =>
        SessionMessageQueueStore.IsWorkingBatchAsync(db, sessionIds, ct, callerFile, callerMember);

    public Task<bool> BlocksGenericLaunchResumeAsync(Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        CheckCompactionAdmission.BlocksGenericLaunchResumeAsync(db, sessionId, startedAt, ct);

    public Task<bool> ClosesSeatAsync(Guid physicalAgentId, CancellationToken ct) =>
        CheckCompactionAdmission.ClosesSeatAsync(db, physicalAgentId, ct);

    public IAdmissionTracking CaptureAdmissionTracking(AgentTask task) => new AdmissionTracking(db, task);

    public Task<AgentTask?> ReadAdmissionRevisionAsync(
        Guid taskId, Guid revision, AgentTaskStatus status, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Id == taskId && t.ConcurrencyToken == revision && t.Status == status)
            .SingleOrDefaultAsync(ct);

    public async Task<int> UpdateAdmissionRevisionFailedAsync(
        Guid taskId, Guid revision, AgentTaskStatus status, Guid newRevision, string reason,
        AgentTaskFailureCode? failureCode, DateTime now, bool callerDebt, CancellationToken ct)
    {
        var expected = db.AgentTasks.Where(t => t.Id == taskId && t.ConcurrencyToken == revision && t.Status == status);
        var unlocked = db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE SKIP LOCKED").Select(t => t.Id);
        return await expected.Where(t => unlocked.Contains(t.Id)).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, AgentTaskStatus.Failed)
            .SetProperty(t => t.ConcurrencyToken, newRevision)
            .SetProperty(t => t.FailureReason, reason)
            .SetProperty(t => t.FailureCode, failureCode)
            .SetProperty(t => t.CompletedAt, now)
            .SetProperty(t => t.NextCheckAt, t => callerDebt ? null : t.NextCheckAt), ct);
    }

    public Task<List<AgentTask>> ListStallCandidatesAsync(
        IReadOnlyCollection<Guid> ids, DateTime now, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => ids.Contains(t.Id) && t.Status == AgentTaskStatus.Queued
                && (t.DispatchNotBeforeAt == null || t.DispatchNotBeforeAt <= now)
                && !db.AgentTaskAdmissionRetries.Any(r => r.TaskId == t.Id && r.Revision == t.ConcurrencyToken
                    && (r.TerminalReason != null || r.NextAttemptAt > now)))
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id)
            .ToListAsync(ct);

    public async Task<AdmissionQueueEvent?> LatestAdmissionQueueEventAsync(
        Guid taskId, string resumedPrefix, CancellationToken ct)
    {
        var entry = await db.AgentTaskEvents.Where(e => e.AgentTaskId == taskId
                && (e.Type == AgentTaskEventType.Retried || e.Type == AgentTaskEventType.Replied
                    || e.Type == AgentTaskEventType.Escalated
                    || (e.Type == AgentTaskEventType.Rerouted && e.Detail.StartsWith(resumedPrefix))))
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id)
            .Select(e => new { e.Id, e.At }).FirstOrDefaultAsync(ct);
        return entry is null ? null : new AdmissionQueueEvent(entry.Id, entry.At);
    }

    public Task PruneClosedQueuedAlertMarkersAsync(string kind, string resumedPrefix, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH closed AS MATERIALIZED (
                SELECT marker."TaskId", marker."Kind", marker."EntryId"
                FROM "AgentTaskAdmissionAlerts" marker
                LEFT JOIN "AgentTasks" task ON task."Id" = marker."TaskId"
                WHERE marker."Kind" = {kind}
                    AND (task."Id" IS NULL OR task."Status" <> {(int)AgentTaskStatus.Queued}
                        OR task."Attempt" <> marker."Attempt"
                        OR marker."EntryId" <> COALESCE((
                            SELECT event."Id" FROM "AgentTaskEvents" event
                            WHERE event."AgentTaskId" = task."Id"
                                AND (event."Type" IN ({(int)AgentTaskEventType.Retried}, {(int)AgentTaskEventType.Replied},
                                    {(int)AgentTaskEventType.Escalated})
                                    OR (event."Type" = {(int)AgentTaskEventType.Rerouted}
                                        AND event."Detail" LIKE {resumedPrefix + "%"}))
                            ORDER BY event."At" DESC, event."Id" DESC
                            LIMIT 1
                        ), task."Id"))
                LIMIT 100
            ), locked AS (
                SELECT marker."TaskId", marker."Kind", marker."EntryId"
                FROM "AgentTaskAdmissionAlerts" marker
                JOIN closed ON marker."TaskId" = closed."TaskId" AND marker."Kind" = closed."Kind"
                    AND marker."EntryId" = closed."EntryId"
                FOR UPDATE OF marker SKIP LOCKED
            )
            DELETE FROM "AgentTaskAdmissionAlerts" marker USING locked
            WHERE marker."TaskId" = locked."TaskId" AND marker."Kind" = locked."Kind"
                AND marker."EntryId" = locked."EntryId"
            """, ct);

    public Task<bool> IsQueuedRevisionUnlockedAsync(Guid taskId, Guid revision, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE SKIP LOCKED")
            .AsNoTracking().AnyAsync(t => t.ConcurrencyToken == revision && t.Status == AgentTaskStatus.Queued, ct);

    public Task<bool> SessionIsLiveAsync(Guid sessionId, string? expectedModelId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(
            s => s.Id == sessionId
                && (expectedModelId == null || s.EffectiveModelId == expectedModelId)
                && StandingAgentWait.LiveSessionStatuses.Contains(s.Status), ct);

    public async Task<long> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct) =>
        await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence, ct) ?? 0;

    public async Task<AgentIncident?> FindPooledWorkingIncidentAsync(
        Guid sessionId, string marker, CancellationToken ct)
    {
        var local = db.AgentIncidents.Local.FirstOrDefault(incident =>
            incident.Kind == AgentIncidentKind.PooledSessionWorkingPastTtl
            && incident.SessionId == sessionId
            && incident.FailureReason != null
            && incident.FailureReason.StartsWith(marker, StringComparison.Ordinal));
        if (local is not null)
            return local;
        return await db.AgentIncidents.FirstOrDefaultAsync(incident =>
            incident.Kind == AgentIncidentKind.PooledSessionWorkingPastTtl
            && incident.SessionId == sessionId
            && incident.FailureReason != null
            && incident.FailureReason.StartsWith(marker), ct);
    }

    public Task<List<DispatcherTranscriptRow>> ListTranscriptRowsAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(entry => sessionIds.Contains(entry.AgentSessionId))
            .Select(entry => new DispatcherTranscriptRow(
                entry.AgentSessionId, entry.Sequence, entry.Kind, entry.CreatedAt, entry.Text))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AgentTask>> ListTasksByIdsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(task => ids.Contains(task.Id)).ToDictionaryAsync(task => task.Id, ct);

    public Task<Agent?> SingleAgentUntrackedAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<bool> HasTaskOnSeatAsync(Guid agentId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.AgentId == agentId || t.AgentSessionId == sessionId, ct);

    private IQueryable<TaskSupervisionNotice> PendingNotices(Guid sessionId) =>
        db.TaskSupervisionNotices.Where(n => n.RecipientSessionId == sessionId && n.State == TaskSupervisionNoticeState.Pending);

    public Task<bool> GhostSeatHasOpenWorkAsync(Guid agentId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t =>
            (t.AgentId == agentId || t.AgentSessionId == sessionId)
            && (t.SourceLandingOperationId != null || t.Status == AgentTaskStatus.Queued
                || t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                || t.Status == AgentTaskStatus.Blocked || PendingNotices(sessionId).Any()), ct);

    public async Task<bool> HasSeatHoldAsync(
        Guid agentId, Guid sessionId, AgentTask task, Guid? reportEventId, DateTime cutoff, CancellationToken ct)
    {
        var taskId = task.Id;
        // A retained Blocked event cannot make a later deadline owe another report.
        if (reportEventId is Guid report && task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is Guid caller
            && (task.ReceivedReportSessionId != caller || task.ReceivedReportCompletedAt != task.CompletedAt)
            && await db.AgentTaskEvents.AnyAsync(e => e.Id == report && e.AgentTaskId == taskId
                && e.Type == AgentTaskEventType.Failed && e.At == task.CompletedAt
                && !db.AgentTaskLandNotifications.Any(n => n.SourceEventId == e.Id && n.TaskId == taskId
                    && n.ParentSessionId == caller && n.Kind == LandNotificationKind.TaskCompletion
                    && n.ConfirmedAt != null && n.ConfirmingPromptSequence != null), ct))
            return true;

        return await db.AgentSessions.AnyAsync(s => s.Id == sessionId && (
            PoolDelegateReleaseQueries.Reservations(db).Any(p => p.AgentId == agentId)
            || db.Agents.Any(a => a.Id != agentId && a.PersistentSessionId == sessionId.ToString())
            || db.Cards.Any(c => c.OwnerSessionId == s.Id)
            || PendingNotices(sessionId).Any()
            || db.AgentTasks.Any(t => (t.AgentSessionId == s.Id || t.AgentId == agentId || t.ParentSessionId == s.Id || t.ParentTaskId == taskId)
                && (t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed && t.Status != AgentTaskStatus.Canceled
                    || t.AgentSessionId == s.Id && (t.CompletedAt == null || t.CompletedAt >= cutoff || t.RepliedAt >= cutoff
                        || t.SourceLandingOperationId != null)))), ct)
            || await new TerminalRunnerSeatReleaseStore(db).HasPendingDeliveryAsync(sessionId, taskId, ct);
    }

    public Task<bool> HasUnpublishedSeatIncidentAsync(Guid sessionId, DateTime startedAt, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId && i.CreatedAt >= startedAt
            && i.Kind == AgentIncidentKind.DelegateReleaseUnresolved
            && i.FailureReason == IAgentTaskDispatcherStore.UnpublishedSeat, ct);

    public Task<GhostSeatActivity?> ReadGhostSeatActivityAsync(
        Guid sessionId, DateTime startedAt, string? runnerId, Guid? runnerStoreId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.Status == SessionStatus.Running
                && s.StartedAt == startedAt && s.RunnerId == runnerId
                && s.RunnerStoreId == runnerStoreId)
            .Select(s => new GhostSeatActivity(
                s.LastSeenAt, s.CodexTokenCountAt,
                db.TranscriptEntries.Where(t => t.AgentSessionId == s.Id)
                    .OrderByDescending(t => t.Sequence).Select(t => (DateTime?)t.CreatedAt).FirstOrDefault()))
            .SingleOrDefaultAsync(ct);

    public bool IsAdmissionStorageFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            // A killed git child is a dispatch failure, not a storage fault to retry.
            if (current is NpgsqlException or DbUpdateException
                || current is TimeoutException and not GitCommandTimeoutException)
                return true;
        return false;
    }

    public bool IsTransientAdmissionFailure(Exception ex)
    {
        if (PostgresFailure(ex) is { } pg)
            return pg.SqlState is "55P03" or "40P01" or "40001" or "57014" or "57P01" or "57P02" or "57P03"
                or "53300" or "53400"
                || pg.SqlState.StartsWith("08", StringComparison.Ordinal);
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is TimeoutException || current is NpgsqlException { IsTransient: true })
                return true;
        return false;
    }

    public string? PostgresSqlState(Exception ex) => PostgresFailure(ex)?.SqlState;

    public string DispatchFailureDetail(Exception ex)
    {
        if (PostgresFailure(ex) is { } postgres)
        {
            var update = new DbUpdateException("Database rejected dispatcher work.", postgres);
            return $"{TranscriptBindingIncidentStore.DescribeDbFailure(update)} (SQLSTATE {postgres.SqlState})";
        }

        // A validation refusal names its field even when an inner timeout would otherwise
        // collapse the whole failure to a storage label. One walk covers both.
        if (DispatchFailureText.TryDetail(ex, out var named))
            return named;

        return IsAdmissionStorageFailure(ex)
            ? $"Storage operation failed ({ex.GetBaseException().GetType().Name})"
            : ex.Message;
    }

    public string CapacityFailureLabel(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg)
                return pg.SqlState;
        }

        return DispatchFailureText.Detail(ex);
    }

    private static PostgresException? PostgresFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is PostgresException postgres)
                return postgres;
        return null;
    }

    private sealed class AdmissionTracking : IAdmissionTracking
    {
        private readonly AppDbContext _db;
        private readonly Dictionary<object, PendingWrite> _pending;

        public AdmissionTracking(AppDbContext db, AgentTask task)
        {
            _db = db;
            _pending = db.ChangeTracker.Entries()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                    && (e.Entity is not AgentTask tracked || tracked.Id != task.Id))
                .ToDictionary(e => e.Entity, e => new PendingWrite(e.State, e.OriginalValues.Clone(),
                    e.CurrentValues.Clone(), e.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToArray()),
                    ReferenceEqualityComparer.Instance);
        }

        public bool OwnsTracking(object entity) => !_pending.ContainsKey(entity);

        public void Reset(bool claimCommitted)
        {
            foreach (var entry in _db.ChangeTracker.Entries().ToList())
                if (OwnsTracking(entry.Entity))
                    entry.State = EntityState.Detached;

            if (claimCommitted)
                return;
            foreach (var (entity, write) in _pending)
            {
                var entry = _db.Entry(entity);
                entry.State = write.State == EntityState.Added ? EntityState.Added : EntityState.Unchanged;
                entry.CurrentValues.SetValues(write.Current);
                entry.OriginalValues.SetValues(write.Original);
                if (write.State == EntityState.Deleted)
                    entry.State = EntityState.Deleted;
                foreach (var property in write.Modified)
                    entry.Property(property).IsModified = true;
            }
        }

        private sealed record PendingWrite(EntityState State, PropertyValues Original, PropertyValues Current, string[] Modified);
    }
}
