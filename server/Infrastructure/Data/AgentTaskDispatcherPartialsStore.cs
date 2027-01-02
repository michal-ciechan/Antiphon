using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IAgentTaskDispatcherPartialsStore"/> over the dispatcher's scoped context.</summary>
public sealed class AgentTaskDispatcherPartialsStore(AppDbContext db) : IAgentTaskDispatcherPartialsStore
{
    private readonly AppDbContext _db = db;

    public ITaskDeadlineStore Deadlines { get; } = new TaskDeadlineStore(db);

    public ICeilingHoldFactsStore CeilingFacts { get; } = new CeilingHoldFactsStore(db);

    public Task<List<AgentTaskProviderWaitRow>> ProviderWaitCandidatesAsync(CancellationToken ct) =>
        _db.AgentTasks.AsNoTracking()
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.AgentKind == AgentKind.ClaudeCode && t.AgentSessionId != null && t.DispatchedAt != null)
            .OrderBy(t => t.DispatchedAt).ThenBy(t => t.Id)
            .Select(t => new AgentTaskProviderWaitRow { Id = t.Id, AgentSessionId = t.AgentSessionId }).ToListAsync(ct);

    public Task<Agent?> PinnedAgentAsync(Guid pinnedId, CancellationToken ct) =>
        _db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == pinnedId && a.WorkerArchivedAt == null, ct);

    public Task<List<Agent>> WarmPoolCandidatesAsync(AgentTask task, CancellationToken ct) =>
        _db.Agents.AsNoTracking()
            .Where(a => a.IsPoolDelegate
                && a.WorkerArchivedAt == null
                && a.Status == AgentStatus.Idle
                && a.PoolIdleSince != null
                && !PoolDelegateReleaseQueries.WithRequestedAlias(_db).Any(t => t.AgentId == a.Id)
                && a.ModelLevel == task.ModelLevel
                && a.PoolProjectId == task.ProjectId
                && a.Kind == task.AgentKind
                && a.RunnerId == task.RunnerId)
            .ToListAsync(ct);

    public Task ReloadAsync(AgentTask task, CancellationToken ct) => _db.Entry(task).ReloadAsync(ct);

    public Task<AgentSession?> CeilingSessionAsync(Guid sessionId, CancellationToken ct) =>
        _db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> ParentSessionAsync(Guid parentId, CancellationToken ct) =>
        _db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == parentId, ct);

    public Task<long?> TranscriptFloorAsync(AgentSession parent, CancellationToken ct) =>
        _db.TranscriptEntries.Where(t => t.AgentSessionId == parent.Id).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<StageOutcome?> PriorReviewOutcomeAsync(Guid cardId, AgentTask task, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(_db.StageOutcomes.AsNoTracking(), _db)
            .Where(outcome => outcome.CardId == cardId
                && outcome.Stage == OrchestrationStage.Review
                && outcome.StageTaskId != null
                && outcome.StageTaskId != task.Id
                && (outcome.Outcome == StageOutcomeKind.Found || outcome.Outcome == StageOutcomeKind.Clean))
            .OrderByDescending(outcome => outcome.RecordedAt)
            .ThenByDescending(outcome => outcome.Id)
            .FirstOrDefaultAsync(ct);

    public void AddTaskEvent(AgentTaskEvent taskEvent) => _db.AgentTaskEvents.Add(taskEvent);

    public void AddSupervisionNotice(TaskSupervisionNotice notice) => _db.TaskSupervisionNotices.Add(notice);

    public async Task<bool> TrySaveFencedAsync(Guid taskId, int attempt, Guid sessionId, DateTime generation, CancellationToken ct)
    {
        var previousFence = _db.RuntimeActionTaskFence;
        _db.RuntimeActionTaskFence = new(taskId, attempt, sessionId, generation);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
        finally { _db.RuntimeActionTaskFence = previousFence; }
    }

    public Task<BootStallOwnershipRow?> BootStallOwnershipAsync(Guid sessionId, DateTime? dispatched, string marker, CancellationToken ct) =>
        _db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new BootStallOwnershipRow
            {
                Status = s.Status,
                EndedAt = s.EndedAt,
                Brief = _db.SessionQueuedMessages
                    .Where(m => m.AgentSessionId == sessionId
                        && m.Origin == QueuedMessageOrigin.Delegation
                        && (dispatched == null || m.CreatedAt >= dispatched)
                        && m.Body.Contains(marker))
                    .OrderBy(m => m.Sequence)
                    .Select(m => (QueuedMessageStatus?)m.Status)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);

    IBootStallWarningStore IAgentTaskDispatcherPartialsStore.OpenBootStallWarningStore(BootTurnReader readBootTurn) =>
        WarningStoreOver(new AppDbContext((DbContextOptions<AppDbContext>)_db.GetService<IDbContextOptions>()), readBootTurn);

    /// <summary>The boot warning writer's store over <paramref name="writerDb"/> (the CARD-1151 test seam builds its own).</summary>
    internal static IBootStallWarningStore WarningStoreOver(AppDbContext writerDb, BootTurnReader readBootTurn) =>
        new BootStallWarningStore(writerDb, (sessionId, clock, ct) => readBootTurn(new BootReplyStore(writerDb), sessionId, clock, ct));

    public Task UpsertAdmissionRetryAsync(Guid taskId, Guid revision, int attempts, DateTime now, DateTime next, string? terminal,
        Guid? waitId, string? actionKey, int? grantVersion, bool transient, string reason, string exhausted, int backoffSeconds,
        int attemptLimit, CancellationToken ct) =>
        // MVCC can read the task's old revision even while a different transaction holds its row
        // lock. The receipt has its own key and no FK to that row. Only a due failure spends an
        // attempt, including when two replicas saw the same queued snapshot before either failed.
        _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTaskAdmissionRetries" AS retry
                ("TaskId", "Revision", "Attempts", "FirstFaultAt", "NextAttemptAt", "TerminalReason",
                 "WaitId", "ActionKey", "GrantVersion")
            SELECT "Id", "ConcurrencyToken", {attempts}, {now}, {next}, {terminal},
                {waitId}, {actionKey}, {grantVersion}
            FROM "AgentTasks"
            WHERE "Id" = {taskId} AND "ConcurrencyToken" = {revision}
                AND "Status" = {(int)AgentTaskStatus.Queued}
            ON CONFLICT ("TaskId", "Revision") DO UPDATE SET
                "Attempts" = retry."Attempts" + EXCLUDED."Attempts",
                "NextAttemptAt" = {now} + make_interval(secs => {backoffSeconds} * (retry."Attempts" + 1)),
                "TerminalReason" = CASE
                    WHEN NOT {transient} THEN {reason}
                    WHEN retry."Attempts" + 1 >= {attemptLimit} THEN {exhausted}
                END,
                "WaitId" = COALESCE(EXCLUDED."WaitId", retry."WaitId"),
                "ActionKey" = COALESCE(EXCLUDED."ActionKey", retry."ActionKey"),
                "GrantVersion" = COALESCE(EXCLUDED."GrantVersion", retry."GrantVersion")
            WHERE retry."TerminalReason" IS NULL AND (NOT {transient} OR retry."NextAttemptAt" <= {now})
            """, ct);

    public Task<AgentTaskAdmissionRetry?> AdmissionRetryAsync(Guid taskId, Guid revision, CancellationToken ct) =>
        _db.AgentTaskAdmissionRetries.AsNoTracking()
            .SingleOrDefaultAsync(r => r.TaskId == taskId && r.Revision == revision, ct);

    public Task<ITransactionScope> BeginTransactionAsync(CancellationToken ct) => new EfUnitOfWork(_db).BeginAsync(ct, joinExisting: false);

    public Task<bool> IsQueuedRevisionUnlockedAsync(Guid taskId, Guid revision, CancellationToken ct) =>
        _db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE SKIP LOCKED")
            .AsNoTracking().AnyAsync(t => t.ConcurrencyToken == revision && t.Status == AgentTaskStatus.Queued, ct);
}
