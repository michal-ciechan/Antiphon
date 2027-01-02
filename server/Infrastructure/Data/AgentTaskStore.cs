using System.Linq.Expressions;
using System.Reflection;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentTaskStore"/> over one context. Each query is the one
/// <c>AgentTaskService</c> ran, including the card <c>FOR NO KEY UPDATE</c> fence, the handoff and answer
/// <c>FOR UPDATE</c> locks, the host-budget advisory lock, and the conditional poll and park updates.
/// </summary>
public sealed class AgentTaskStore(AppDbContext db) : IAgentTaskStore
{
    public bool InTransaction => db.Database.CurrentTransaction is not null;

    public ITaskWorkspaceContextStore TaskWorkspaceContexts { get; } = new TaskWorkspaceContextStore(db);

    public IUnitOfWork UnitOfWork { get; } = new EfUnitOfWork(db);

    public IRowLocks RowLocks { get; } = new EfRowLocks(db);

    public IAgentTaskCardBinderStore CardBinder { get; } = new AgentTaskCardBinderStore(db);

    public IReviewRoundReader ReviewRounds { get; } = new ReviewRoundReader(db);

    public IAdvisoryLocks AdvisoryLocks { get; } = new EfAdvisoryLocks(db);

    public IDelegationOpenGateStore OpenGate { get; } = new DelegationOpenGateStore(db);

    public IFailedTaskSessionOwnershipStore FailedOwnership { get; } = new FailedTaskSessionOwnershipStore(db);

    public ICeilingHoldFactsStore CeilingHolds { get; } = new CeilingHoldFactsStore(db);

    public ILandCompletionFactsStore LandCompletion { get; } = new LandCompletionFactsStore(db);

    public ICapacityRecoveryStore CapacityRecovery { get; } = new CapacityRecoveryStore(db);

    public ITerminalTaskResidueStore TerminalResidue { get; } = new TerminalTaskResidueStore(db);

    public IMergeHelperOutcomeStore MergeHelper { get; } = new MergeHelperOutcomeStore(db);

    public IDispatchModelAliasStore ModelAlias { get; } = new DispatchModelAliasStore(db);

    public ICommitRecoveryObligationsStore CommitRecovery { get; } = new CommitRecoveryObligationsStore(db);

    public IPoolDelegateReleaseStore PoolRelease { get; } = new PoolDelegateReleaseStore(db);

    public async Task<ITransactionScope?> BeginIfNoneAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            return null;
        return await new EfUnitOfWork(db).BeginAsync(ct, joinExisting: false);
    }

    public Task<ITransactionScope> BeginAsync(CancellationToken ct) =>
        new EfUnitOfWork(db).BeginAsync(ct, joinExisting: false);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public void AddTask(AgentTask task) => db.AgentTasks.Add(task);

    public void AddTaskEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddNotification(AgentTaskLandNotification notification) => db.AgentTaskLandNotifications.Add(notification);

    public AgentTaskLandNotification? LocalCompletion(Guid taskId, DateTime? completedAt) =>
        db.AgentTaskLandNotifications.Local.SingleOrDefault(n => n.TaskId == taskId
            && n.Kind == LandNotificationKind.TaskCompletion && n.CreatedAt == completedAt);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public void AddQueuedMessage(SessionQueuedMessage message) => db.SessionQueuedMessages.Add(message);

    public void RemoveAgent(Agent agent) => db.Agents.Remove(agent);

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public Task<AgentTask?> FindTaskByTokenHashAsync(string hash, CancellationToken ct) =>
        db.AgentTasks.Where(task => task.TokenHash == hash).FirstOrDefaultAsync(ct);

    public Task<AgentSession?> FindSessionByDelegationHashAsync(string hash, CancellationToken ct) =>
        db.AgentSessions.Where(session => session.DelegationTokenHash == hash).AsNoTracking().FirstOrDefaultAsync(ct);

    public Task<bool> IsStandingOrchestratorSessionAsync(Guid agentId, Guid sessionId, string bundle, CancellationToken ct)
    {
        var persistentId = sessionId.ToString("D");
        return CallerWakeStore.StandingOrchestrators(db, bundle, StandingSpecialistSeats.Role)
            .AnyAsync(a => a.Id == agentId && a.PersistentSessionId == persistentId
                && !db.AgentTasks.Any(t => t.AgentSessionId == sessionId
                    && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)), ct);
    }

    public Task<bool> DelegationHashMatchesSessionAsync(string hash, CancellationToken ct) =>
        db.AgentSessions.Where(session => session.DelegationTokenHash == hash).AnyAsync(ct);

    public Task<DelegationCapability?> FindCapabilityByTokenHashAsync(string hash, CancellationToken ct) =>
        db.DelegationCapabilities.FirstOrDefaultAsync(c => c.TokenHash == hash, ct);

    public async Task<DelegationAssignmentRow?> ReadAssignmentByTokenHashAsync(string hash, CancellationToken ct)
    {
        var task = await db.AgentTasks.Where(row => row.TokenHash == hash).AsNoTracking()
            .Select(row => new
            {
                row.Id,
                row.Attempt,
                row.Status,
                Session = db.AgentSessions.Where(session => session.Id == row.AgentSessionId)
                    .Select(session => (SessionStatus?)session.Status).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        return task is null ? null : new DelegationAssignmentRow(task.Id, task.Attempt, task.Status, task.Session);
    }

    public Task<bool> ReviewerExecutionIsCurrentAsync(
        Guid runId, int iteration, string group, Guid nodeId, CancellationToken ct) =>
        db.ReviewNodeExecutions.AnyAsync(node => node.Id == nodeId && node.RunId == runId
            && node.Iteration == iteration && node.ItemKey == group && node.Kind == ReviewNodeKind.Agent
            && (node.Status == ReviewNodeStatus.Running || node.Status == ReviewNodeStatus.Waiting)
            && db.ReviewRuns.Any(run => run.Id == node.RunId
                && run.Status != ReviewRunStatus.Closed && run.Status != ReviewRunStatus.Merged
                && run.Status != ReviewRunStatus.SkippedBudget
                && node.Iteration == run.Iterations.Max(round => (int?)round.Iteration)), ct);

    public Task<AgentTask> RequireTaskUntrackedFirstAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstAsync(t => t.Id == id, ct);

    public Task<string?> CardOwnerLoginAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId).Select(c => c.OwnerLogin).FirstOrDefaultAsync(ct);

    public Task<AgentTask> RequireTaskUntrackedSingleAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);

    public Task<AgentTask?> FindTaskUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentTask?> FindTaskUntrackedSingleOrDefaultAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentTask?> FindTaskTrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == id, ct);

    public async Task<AgentTask?> LockForCancellationAsync(Guid id, bool interactive, CancellationToken ct)
    {
        // Preserve the connection's budget for the later session, provider and agent writes.
        var previous = interactive
            ? await db.Database.SqlQueryRaw<string>("SELECT current_setting('lock_timeout') AS \"Value\"").SingleAsync(ct)
            : null;
        var entry = db.AgentTasks.Local.FindEntry(id);
        AgentTask? locked = null;
        try
        {
            if (interactive)
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '500ms'", ct);
            if (entry is null)
                locked = await db.AgentTasks.FromSqlInterpolated(
                    $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE").SingleOrDefaultAsync(ct);
            else
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE", ct);
        }
        catch (Exception ex) when (ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            throw new ConflictException(
                "The task is being prepared. It was not canceled. Retry cancellation.", ex, "task_being_prepared");
        }
        if (previous is not null)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('lock_timeout', {previous}, true)", ct);
        if (entry is null) return locked;
        // A scoped caller can already be tracking the pre-dispatch revision.
        await entry.ReloadAsync(ct);
        return entry.State == EntityState.Detached ? null : entry.Entity;
    }

    public Task<bool> TryLockQueuedRevisionAsync(Guid id, Guid revision, CancellationToken ct) =>
        new AgentTaskDispatcherPartialsStore(db).IsQueuedRevisionUnlockedAsync(id, revision, ct);

    public Task<Agent?> FindAgentUntrackedAsync(Guid id, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<AgentSupervisionState?> FindSupervisionStateUntrackedAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking().FirstOrDefaultAsync(s => s.AgentId == agentId, ct);

    public Task<Agent?> FindAgentTrackedAsync(Guid id, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<Agent?> FindAgentUntrackedSingleOrDefaultAsync(Guid? id, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(card => card.Id == cardId).Select(card => card.Identifier).FirstOrDefaultAsync(ct);

    public Task<AgentTask?> FindLatestBlockedOnAgentAsync(Guid agentId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == agentId && t.Status == AgentTaskStatus.Blocked)
            .OrderByDescending(t => t.CompletedAt)
            .ThenByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<bool> SessionIsLiveAsync(Guid blockedSessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(
            s => s.Id == blockedSessionId
                && StandingAgentWait.LiveSessionStatuses.Contains(s.Status), ct);

    public Task<int> CountOnRootAsync(Guid root, CancellationToken ct) =>
        db.AgentTasks.CountAsync(t => t.RootTaskId == root, ct);

    public async Task<decimal> SumCostOnRootAsync(Guid root, CancellationToken ct) =>
        await db.AgentTasks.Where(t => t.RootTaskId == root).SumAsync(t => (decimal?)t.CostUsd, ct) ?? 0m;

    public Task<Guid?> FindCardBoardIdAsync(Guid boundCardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == boundCardId).Select(c => (Guid?)c.BoardId).FirstOrDefaultAsync(ct);

    public Task<bool?> FindProjectCommitOnSettleAsync(Guid pid, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(p => p.Id == pid).Select(p => p.CommitOnSettle).FirstOrDefaultAsync(ct);

    public Task<List<AgentTaskLanding>> ListLandingsAsync(Guid ownerId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == ownerId).ToListAsync(ct);

    public async Task<AgentTaskCardAdmissionRow> ReadCardAdmissionAsync(Guid cardId, CancellationToken ct)
    {
        var row = await db.Cards.AsNoTracking().Where(c => c.Id == cardId)
            .Select(c => new AgentTaskCardAdmissionRow(c.Status, c.ArchivedAt, c.BoardId, c.Identifier,
                c.ActiveWorkflowRunId, c.RequiredPlatform, c.CodeVerificationPolicy, c.ReviewVerificationPolicy))
            .SingleAsync(ct);
        return row;
    }

    public Task LockCardForNoKeyUpdateAsync(Guid admissionCardId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Cards\" WHERE \"Id\" = {admissionCardId} FOR NO KEY UPDATE", ct);

    public Task<Card> RequireCardUntrackedAsync(Guid admissionCardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().SingleAsync(c => c.Id == admissionCardId, ct);

    public Task LockHandoffForUpdateAsync(Guid actionId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"PipelineHandoffActions\" WHERE \"Id\" = {actionId} FOR UPDATE", ct);

    public Task<PipelineHandoffAction?> FindHandoffTrackedAsync(Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffActions.SingleOrDefaultAsync(a => a.Id == actionId, ct);

    public Task<bool> HandoffSettlementMatchesAsync(
        PipelineHandoffAction handoff, AgentTask predecessor, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.Id == handoff.SettlementEventId
            && e.AgentTaskId == handoff.PredecessorTaskId && e.Type == AgentTaskEventType.Completed
            && e.At == predecessor.CompletedAt && e.At == handoff.SettledAt, ct);

    public Task<string?> SuccessorFenceReasonAsync(AgentTask predecessor, CancellationToken ct) =>
        TaskSuccessorFence.ReasonAsync(db, predecessor, ct);

    public Task<CardWorkflowRun?> FindWorkflowRunUntrackedAsync(Guid runId, CancellationToken ct) =>
        db.CardWorkflowRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);

    public Task<bool> CardHasOpenBlockerAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.Where(c => c.Id == cardId)
            .AnyAsync(c => c.BlockedBy.AsQueryable().Any(CardBlockers.IsOpenBlocker), ct);

    public Task LockHostBudgetAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtext('antiphon-host-budget'))", cancellationToken: ct);

    public Task<int?> FindHostBudgetMaxAsync(string host, CancellationToken ct) =>
        db.HostBudgets.AsNoTracking().Where(b => b.HostId == host).Select(b => b.MaxInFlight).SingleOrDefaultAsync(ct);

    public Task<int> CountHostOccupiedAsync(string? runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().CountAsync(t => t.RunnerId == runnerId
            && !t.CapacityWaitRetained && (t.Status == AgentTaskStatus.Queued
                || t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<RequiredPlatform?> FindTaskRequiredPlatformAsync(Guid priorId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == priorId)
            .Select(t => (RequiredPlatform?)t.RequiredPlatform).FirstOrDefaultAsync(ct);

    public Task<RequiredPlatform?> FindCardRequiredPlatformAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId)
            .Select(c => (RequiredPlatform?)c.RequiredPlatform).FirstOrDefaultAsync(ct);

    public Task<string?> CompletionHeaderAsync(Guid taskId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(message => message.SourceTaskId == taskId && message.NoteHeader != null
                && (message.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                    n.Id == message.SourceLandNotificationId && n.Kind == LandNotificationKind.TaskCompletion)))
            .OrderByDescending(message => message.CreatedAt)
            .Select(message => message.NoteHeader)
            .FirstOrDefaultAsync(ct);

    public Task<string?> FindAgentLaunchEnvJsonAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.LaunchEnvJson).FirstOrDefaultAsync(ct);

    public Task<string?> FindPersistentSessionLaunchEnvJsonAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.PersistentSessionId == persistentSessionId)
            .Select(a => a.LaunchEnvJson).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindSessionCardProjectAsync(Guid sessionId, CancellationToken ct) =>
        (from session in db.AgentSessions.AsNoTracking()
         join card in db.Cards.AsNoTracking() on session.CardId equals card.Id
         join board in db.Boards.AsNoTracking() on card.BoardId equals board.Id
         where session.Id == sessionId
         select (Guid?)board.ProjectId).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindPersistentAgentProjectAsync(string persistentSessionId, CancellationToken ct) =>
        (from agent in db.Agents.AsNoTracking()
         join board in db.Boards.AsNoTracking() on agent.BoardId equals board.Id
         where agent.PersistentSessionId == persistentSessionId
         select (Guid?)board.ProjectId).FirstOrDefaultAsync(ct);

    public Task<Agent> ResolveStandingAgentAsync(string reference, string fieldName, CancellationToken ct) =>
        StandingAgentResolver.ResolveAsync(db, reference, fieldName, ct);

    public async Task<AgentTaskTotals> LoadNonSpecialistTotalsAsync(CancellationToken ct)
    {
        // One statement: conditional counts per status and SUM(cost) in one grouped row over a constant key, and the distinct
        // roots in a scalar subquery. CARD-2933 review: COUNT(DISTINCT root) inside the grouped row made Postgres sort every
        // row (spilling to disk at 200,000 tasks, with no parallel workers) and was slower than the three statements it
        // replaced; the subquery keeps the counts a parallel aggregate and hashes the roots. No rows gives no group, read as
        // empty totals.
        var roots = db.AgentTasks.AsNoTracking().Where(AgentTaskRoles.NotSpecialist).Select(t => t.RootTaskId).Distinct();
        var row = await db.AgentTasks.AsNoTracking().Where(AgentTaskRoles.NotSpecialist)
            .GroupBy(t => 1)
            .Select(g => new
            {
                Queued = g.Count(t => t.Status == AgentTaskStatus.Queued),
                Dispatched = g.Count(t => t.Status == AgentTaskStatus.Dispatched),
                Working = g.Count(t => t.Status == AgentTaskStatus.Working),
                Blocked = g.Count(t => t.Status == AgentTaskStatus.Blocked),
                Succeeded = g.Count(t => t.Status == AgentTaskStatus.Succeeded),
                Failed = g.Count(t => t.Status == AgentTaskStatus.Failed),
                Canceled = g.Count(t => t.Status == AgentTaskStatus.Canceled),
                Runs = roots.Count(),
                Cost = g.Sum(t => t.CostUsd),
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return new AgentTaskTotals([], 0, 0m);
        var byStatus = new List<AgentTaskStatusCount>
        {
            new(AgentTaskStatus.Queued, row.Queued), new(AgentTaskStatus.Dispatched, row.Dispatched),
            new(AgentTaskStatus.Working, row.Working), new(AgentTaskStatus.Blocked, row.Blocked),
            new(AgentTaskStatus.Succeeded, row.Succeeded), new(AgentTaskStatus.Failed, row.Failed),
            new(AgentTaskStatus.Canceled, row.Canceled),
        };
        return new AgentTaskTotals(byStatus.Where(s => s.Count > 0).ToList(), row.Runs, row.Cost);
    }

    public async Task<List<AgentTaskScopeCandidateRow>> ListNonSpecialistScopeRowsAsync(CancellationToken ct)
    {
        var rows = await db.AgentTasks.AsNoTracking().Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new { t.Id, t.RootTaskId, t.Status, t.CostUsd, t.CardId, t.ProjectId })
            .ToListAsync(ct);
        return rows.Select(t => new AgentTaskScopeCandidateRow(t.Id, t.RootTaskId, t.Status, t.CostUsd, t.CardId, t.ProjectId)).ToList();
    }

    public async Task<List<AgentTask>> LoadListCandidatesAsync(
        Guid? rootId, IReadOnlyCollection<AgentTaskStatus>? statuses, bool includeChecks, DateTime? since,
        bool landPending, CancellationToken ct)
    {
        var query = db.AgentTasks.AsNoTracking();
        if (rootId is { } root) query = query.Where(t => t.RootTaskId == root);
        if (statuses is { Count: > 0 })
        {
            var requested = statuses.ToArray();
            query = query.Where(t => requested.Contains(t.Status));
        }
        if (!includeChecks) query = query.Where(AgentTaskRoles.NotSpecialist);
        if (landPending) query = query.Where(t => t.LandRequestedAt != null || t.LandStartedAt != null);
        if (since is { } windowStart)
        {
            query = query.Where(t => t.CompletedAt >= windowStart
                || (t.Status != AgentTaskStatus.Succeeded
                    && t.Status != AgentTaskStatus.Failed
                    && t.Status != AgentTaskStatus.Canceled));
        }

        return await query.OrderBy(t => t.CreatedAt).Select(ListRow()).ToListAsync(ct);
    }

    /// <summary>
    /// The long texts of a task, which no list shows: a week of tasks has 35 MB of them, and every listing read them all
    /// (CARD-2940).
    /// </summary>
    private static readonly string[] NotListed =
    [
        nameof(AgentTask.Goal), nameof(AgentTask.Result), nameof(AgentTask.CheckFactsSnapshotJson),
        nameof(AgentTask.WorktreeBasePreviewJson), nameof(AgentTask.ProgressBaselineJson), nameof(AgentTask.NextHandoff),
    ];

    private static Expression<Func<AgentTask, AgentTask>>? s_listRow;

    /// <summary>t => new AgentTask { ... } with every mapped column except <see cref="NotListed"/>.</summary>
    private Expression<Func<AgentTask, AgentTask>> ListRow()
    {
        if (s_listRow is { } built)
            return built;
        var task = Expression.Parameter(typeof(AgentTask), "t");
        var columns = db.Model.FindEntityType(typeof(AgentTask))!.GetProperties()
            .Select(column => column.PropertyInfo).OfType<PropertyInfo>()
            .Where(property => !NotListed.Contains(property.Name))
            .Select(property => Expression.Bind(property, Expression.Property(task, property)));
        return s_listRow = Expression.Lambda<Func<AgentTask, AgentTask>>(
            Expression.MemberInit(Expression.New(typeof(AgentTask)), columns), task);
    }

    public Task<List<AgentTask>> LoadFamilyCostsAsync(
        IReadOnlyCollection<Guid> rootIds, bool includeChecks, CancellationToken ct)
    {
        var roots = rootIds.ToArray();
        var family = db.AgentTasks.AsNoTracking().Where(t => roots.Contains(t.RootTaskId));
        if (!includeChecks) family = family.Where(AgentTaskRoles.NotSpecialist);
        return family.Select(t => new AgentTask { Id = t.Id, ParentTaskId = t.ParentTaskId, CostUsd = t.CostUsd }).ToListAsync(ct);
    }

    public async Task<Guid> ResolveTaskIdAsync(string idOrShortId, TaskLookupScope scope, CancellationToken ct)
    {
        var tasks = ScopedTasks(scope);
        var value = idOrShortId.Trim();
        if (Guid.TryParse(value, out var full))
        {
            if (!await tasks.AnyAsync(t => t.Id == full, ct))
                throw new NotFoundException(nameof(AgentTask), full);
            return full;
        }

        if (value.Length != 8 || !value.All(Uri.IsHexDigit))
            throw new ValidationException(
                nameof(idOrShortId), $"'{value}' is neither a task id nor an 8-character short id.");

        var prefix = value.ToLowerInvariant();
        var (first, last) = TaskShortId.Range(prefix);
        var matches = await tasks
            .Where(t => t.Id.CompareTo(first) >= 0 && t.Id.CompareTo(last) <= 0)
            .Select(t => t.Id)
            .Take(2)
            .ToListAsync(ct);

        return matches.Count switch
        {
            0 => throw new NotFoundException(nameof(AgentTask), prefix),
            1 => matches[0],
            _ => throw new ConflictException(
                $"Short id '{prefix}' matches more than one task — use the full id."),
        };
    }

    public Task<AgentTask?> FindTaskInScopeAsync(Guid id, TaskLookupScope scope, CancellationToken ct) =>
        ScopedTasks(scope).SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<bool> HasSettlementEventAsync(
        Guid taskId, AgentTaskEventType eventType, DateTime completedAt, Guid eventId, CancellationToken ct) =>
        SettlementEvents(taskId, eventType, completedAt).AnyAsync(e => e.Id == eventId, ct);

    public Task<List<string?>> ListLegacyCompletionSnapshotsAsync(
        Guid taskId, AgentTaskEventType eventType, DateTime completedAt, CancellationToken ct)
    {
        var events = SettlementEvents(taskId, eventType, completedAt);
        return db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == taskId && n.Kind == LandNotificationKind.TaskCompletion
                && n.CompletionSnapshotJson != null && events.Any(e => e.Id == n.SourceEventId))
            .Select(n => n.CompletionSnapshotJson).Take(2).ToListAsync(ct);
    }

    public Task<int> StampPolledReportAsync(
        Guid id, AgentTask task, Guid pollingSessionId, string report, DateTime now, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.Id == id && t.Status == task.Status && t.CompletedAt == task.CompletedAt
                && t.ParentSessionId == pollingSessionId && t.ConcurrencyToken == task.ConcurrencyToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(t => t.ReceivedReportCompletedAt, task.CompletedAt)
                .SetProperty(t => t.ReceivedReportPromptSequence, t =>
                    t.ReceivedReportCompletedAt == task.CompletedAt && t.ReceivedReportSessionId == pollingSessionId
                        ? t.ReceivedReportPromptSequence : null)
                .SetProperty(t => t.ReceivedReportSessionId, pollingSessionId)
                .SetProperty(t => t.LastPolledResultHash, DelegationNoteDigest.Compute(report))
                .SetProperty(t => t.LastPolledResultAt, now), ct);

    public Task<bool> CompletionNoteWasSentAsync(Guid id, DateTime now, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.SourceTaskId == id
                && (m.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                    n.Id == m.SourceLandNotificationId && n.Kind == LandNotificationKind.TaskCompletion))
                && m.Origin == QueuedMessageOrigin.Delegation
                && m.SentAt != null
                && m.SentAt < now)
            .AnyAsync(ct);

    public Task MarkDistillationFullReadAsync(Guid id, DateTime now, CancellationToken ct) =>
        db.OutputDistillations
            .Where(d => d.TaskId == id && d.Outcome == DistillationOutcome.Applied && d.FullReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.FullReadAt, now), ct);

    public Task<List<AgentTask>> ListByRootAsync(Guid rootTaskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.RootTaskId == rootTaskId).ToListAsync(ct);

    public Task<List<AgentTaskEventDto>> ListEventDtosAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == id).OrderBy(e => e.At).ThenBy(e => e.Id)
            .Select(e => new AgentTaskEventDto(e.Type, e.ModelLevel, e.Detail, e.At,
                e.LandingOperationId, e.LandingPublication, e.LandingCleanup, e.LandingMode) { EventId = e.Id })
            .ToListAsync(ct);

    public Task<List<InternalDecisionQuestionHistoryDto>> ListQuestionHistoryAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskDecisionQuestions.AsNoTracking().Where(q => q.AgentTaskId == id)
            .OrderByDescending(q => q.CreatedAt).ThenByDescending(q => q.Id).Take(100)
            .Select(q => new InternalDecisionQuestionHistoryDto(q.Id, q.Attempt, q.AgentSessionId,
                q.RequestId, q.CanonicalPayloadJson, q.PayloadHash, q.PolicyVersion, q.PolicyHash,
                q.GrantId, q.Disposition, q.Reason, q.CreatedAt))
            .ToListAsync(ct);

    public Task<AgentTaskLanding?> FindActiveLandingAsync(Guid landingId, Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == landingId && o.TaskId == taskId, ct);

    public Task<AgentTaskLandRequest?> FindLandRequestAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == requestId, ct);

    public Task<WorktreeCleanupAttempt?> FindCleanupAttemptAsync(Guid operationId, Guid requestId, CancellationToken ct) =>
        db.WorktreeCleanupAttempts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.OperationId == operationId && a.RequestId == requestId, ct);

    public Task<WorktreeCleanupAttempt?> FindCleanupCaptureAsync(
        Guid operationId, Guid? currentCleanupRequestId, CancellationToken ct) =>
        db.WorktreeCleanupAttempts.AsNoTracking()
            .Where(a => a.OperationId == operationId && a.CaptureState != WorktreeCleanupCaptureState.NotNeeded)
            .OrderByDescending(a => a.RequestId == currentCleanupRequestId)
            .ThenByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<List<AgentTaskLandNotification>> ListLandNotesAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == taskId).OrderBy(n => n.CreatedAt).ToListAsync(ct);

    public Task<AgentTaskEvent?> FindLegacyLandEventAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId && e.LandRequestId == null
                && (e.Type == AgentTaskEventType.Landed || e.Type == AgentTaskEventType.AlreadyPresent
                    || e.Type == AgentTaskEventType.LandedWithResidue
                    || e.Type == AgentTaskEventType.LandingCleanup || e.Type == AgentTaskEventType.LandRefused))
            .OrderByDescending(e => e.At).FirstOrDefaultAsync(ct);

    public Task<AgentTaskLandNotification?> FindLegacyLandNoteAsync(Guid sourceEventId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .SingleOrDefaultAsync(n => n.SourceEventId == sourceEventId && n.IsLegacy, ct);

    public Task<List<VerificationExecution>> ListVerificationExecutionsAsync(Guid taskId, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().Where(e => e.TaskId == taskId).OrderBy(e => e.CreatedAt).ToListAsync(ct);

    public Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindSessionUntrackedSingleOrDefaultAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(row => row.Id == sessionId, ct);

    public async Task<bool> IsSessionWorkingAsync(Guid sessionId, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerMemberName] string callerMember = "") =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, FallbackCaller(callerFile, callerMember)))[sessionId];

    public Task<bool> HasDispatchPromptAsync(Guid sessionId, DateTime? since, CancellationToken ct) =>
        HasDispatchPromptAsync(db, sessionId, since, ct);

    internal static Task<bool> HasDispatchPromptAsync(AppDbContext db, Guid sessionId, DateTime? since, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId
            && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt)
            && (since == null || t.Timestamp == null || t.Timestamp >= since), ct);

    public Task<List<SessionQueuedMessage>> DispatchMessagesAsync(Guid sessionId, DateTime? since, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && (since == null || m.CreatedAt >= since))
            .Take(2).ToListAsync(ct);

    public Task<DateTime?> LatestTranscriptAtAsync(Guid sessionId, CancellationToken ct) =>
        LatestTranscriptAt(db, sessionId).FirstOrDefaultAsync(ct);

    /// <summary>
    /// When the session's newest line was stored. Lines are numbered in the order they arrive, so the last number answers
    /// it from one row; max(CreatedAt) has no index and reads the session's whole history.
    /// </summary>
    internal static IQueryable<DateTime?> LatestTranscriptAt(AppDbContext db, Guid sessionId) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId)
            .OrderByDescending(t => t.Sequence).Select(t => (DateTime?)t.CreatedAt);

    public Task<TaskSupervisionNoticeState?> LatestFailureDelegateStateAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.TaskSupervisionNotices.AsNoTracking().Where(n => n.TaskId == taskId
                && n.Attempt == attempt && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate)
            .OrderByDescending(n => n.CreatedAt).Select(n => (TaskSupervisionNoticeState?)n.State)
            .FirstOrDefaultAsync(ct);

    public async Task<TaskParkSyncDto?> FindParkSyncAsync(AgentTask task, CancellationToken ct) =>
        await db.AgentTaskParks.AsNoTracking()
            .Where(p => p.TaskId == task.Id && p.Attempt == task.Attempt
                && p.SyncState != AgentTaskParkSyncState.NotRequired)
            .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            .Select(p => new TaskParkSyncDto(p.Id, p.SyncState.ToString(), p.SyncSourceSha,
                p.SyncReasonCode, p.SyncAttempts, p.SyncNextAttemptAt, p.SourceReadyAt))
            .FirstOrDefaultAsync(ct);

    public async Task<TaskSyncDebtDto?> FindSyncDebtAsync(AgentTask task, CancellationToken ct) =>
        await db.AgentTaskSyncDebts.AsNoTracking()
            .Where(d => d.TaskId == task.Id && d.Attempt == task.Attempt)
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Select(d => new TaskSyncDebtDto(d.Id, d.State.ToString(), d.SourceSha,
                d.ConfirmedSha, d.ReasonCode, d.Attempts, d.NextAttemptAt, d.SourceReadyAt))
            .FirstOrDefaultAsync(ct);

    public Task<List<TaskSupervisionNotice>> ListSupervisionNoticesAsync(Guid taskId, CancellationToken ct) =>
        db.TaskSupervisionNotices.AsNoTracking().Where(n => n.TaskId == taskId)
            .OrderByDescending(n => n.CreatedAt).ThenBy(n => n.Id).Take(32).ToListAsync(ct);

    public Task<StageOutcome> RequireStageOutcomeAsync(Guid id, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleAsync(o => o.Id == id, ct);

    public Task<AgentTask?> FindOpenSupersededReviewerAsync(
        Guid id, bool constrainGeneration, Guid? sessionId, int attempt, CancellationToken ct)
    {
        var candidate = db.AgentTasks.AsNoTracking().Where(task => task.Id == id
            && task.Status != AgentTaskStatus.Succeeded && task.Status != AgentTaskStatus.Failed
            && task.Status != AgentTaskStatus.Canceled
            && db.ReviewNodeExecutions.Any(node => node.Id == task.ReviewerNodeId
                && node.RunId == task.ReviewerRunId
                && (node.Status == ReviewNodeStatus.Superseded
                    || node.Status == ReviewNodeStatus.Skipped && node.Outcome == ReviewNodeExecution.SupersededOutcome)));
        return constrainGeneration
            ? candidate.SingleOrDefaultAsync(task => task.AgentSessionId == sessionId && task.Attempt == attempt, ct)
            : candidate.SingleOrDefaultAsync(ct);
    }

    public Task<bool> SessionHasOtherOpenTaskAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(other => other.Id != taskId && other.AgentSessionId == sessionId
            && (other.Status == AgentTaskStatus.Queued || other.Status == AgentTaskStatus.Dispatched
                || other.Status == AgentTaskStatus.Working || other.Status == AgentTaskStatus.Blocked), ct);

    public Task<List<UnendedWalledSession>> ListUnendedWalledSessionsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct) =>
        (from wall in db.AgentTaskEvents.AsNoTracking()
         join s in db.AgentSessions on wall.AgentSessionId equals s.Id
         where taskIds.Contains(wall.AgentTaskId)
            && (wall.Type == AgentTaskEventType.Rerouted || wall.Type == AgentTaskEventType.Blocked)
            && !db.AgentTaskEvents.Any(later => later.AgentTaskId == wall.AgentTaskId && later.At > wall.At
                && (later.Type == AgentTaskEventType.Dispatched || later.Type == AgentTaskEventType.Failed
                    || later.Type == AgentTaskEventType.Retried && later.AgentSessionId == wall.AgentSessionId))
            && s.StartedAt <= wall.At
            && (s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed
                || db.AgentIncidents.Any(i => i.SessionId == s.Id && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                    && i.FailureReason!.StartsWith(RunnerSlotIntentMarkers.KillGeneration)))
         select new UnendedWalledSession(wall.AgentTaskId, s.Id, s.RunnerId)).ToListAsync(ct);

    public Task<int> CountReroutedEventsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Rerouted, ct);

    public Task<bool> HasUsageWallIncidentAsync(Guid sid, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sid && i.Kind == AgentIncidentKind.ApiErrorTurnDied, ct);

    public Task<RunnerSeatRelease?> FindAttemptReleaseAsync(AgentTask task, CancellationToken ct) =>
        RunnerSeatReleaseQueries.FindAttemptReleaseAsync(db, task, ct);

    public Task<RunnerSeatRelease?> FindConfirmedAttemptReleaseAsync(AgentTask task, CancellationToken ct) =>
        RunnerSeatReleaseQueries.FindConfirmedAttemptReleaseAsync(db, task, ct);

    public Task<bool> HasReleasePendingParkAsync(AgentTask task, Guid releaseId, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().AnyAsync(p =>
            p.TaskId == task.Id && p.Attempt == task.Attempt
            && p.State == AgentTaskParkState.ReleasePending && p.RunnerSeatReleaseId == releaseId
            && p.PublicationReceiptId != null, ct);

    public async Task LockReleasedAnswerAsync(Guid taskId, Guid releaseId, Guid sessionId, Guid? agentId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "RunnerSeatReleases" WHERE "Id" = {releaseId} FOR UPDATE
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE
            """, ct);
        if (agentId is Guid id)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "Agents" WHERE "Id" = {id} FOR UPDATE
                """, ct);
        }
    }

    public Task<List<AgentTaskEvent>> ListQuestionRoundsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId
                && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Conflicted))
            .OrderBy(e => e.At).ThenBy(e => e.Id).ToListAsync(ct);

    public Task MarkParksResumePendingAsync(
        AgentTask task, RunnerSeatRelease release, DateTime resumeAt, Guid? resumeAnswerId, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.TaskId == task.Id && p.Attempt == task.Attempt
                && p.RunnerSeatReleaseId == release.Id && p.PublicationReceiptId != null
                && (p.State == AgentTaskParkState.ReleasePending || p.State == AgentTaskParkState.Parked))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, AgentTaskParkState.ResumePending)
                .SetProperty(p => p.ResumePendingAt, resumeAt)
                .SetProperty(p => p.ResumeInputEventId, resumeAnswerId)
                .SetProperty(p => p.ReasonCode, "park_resume_pending")
                .SetProperty(p => p.Revision, p => p.Revision + 1)
                .SetProperty(p => p.UpdatedAt, resumeAt), ct);

    public async Task<List<ParkReplyFact>> ListParkReplyFactsAsync(AgentTask task, CancellationToken ct)
    {
        var taskId = task.Id;
        var attempt = task.Attempt;
        var admitted = RunnerSeatReleaseQueries.Confirmed(RunnerSeatReleaseQueries.ForAttempt(db, task));
        var rows = await db.AgentTaskParks.AsNoTracking()
            .Where(p => p.TaskId == taskId && p.Attempt == attempt
                && p.PublicationReceiptId != null && p.RunnerSeatReleaseId != null
                && (p.State == AgentTaskParkState.Parked || p.State == AgentTaskParkState.ResumePending))
            .Select(p => new
            {
                Confirmed = db.RunnerSeatReleases.Any(r =>
                    r.Id == p.RunnerSeatReleaseId
                    && r.State == RunnerSeatReleaseState.Confirmed
                    && r.ConfirmedAt != null),
                Admitted = admitted.Any(r => r.Id == p.RunnerSeatReleaseId),
            })
            .ToListAsync(ct);
        return rows.Select(row => new ParkReplyFact(row.Confirmed, row.Admitted)).ToList();
    }

    public Task<bool> HasConfirmedPublishedParkAsync(AgentTask task, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().AnyAsync(p =>
            p.TaskId == task.Id
            && p.Attempt == task.Attempt
            && p.PublicationReceiptId != null
            && p.RunnerSeatReleaseId != null
            && (p.State == AgentTaskParkState.Parked || p.State == AgentTaskParkState.ResumePending)
            && db.RunnerSeatReleases.Any(r =>
                r.Id == p.RunnerSeatReleaseId
                && r.State == RunnerSeatReleaseState.Confirmed
                && r.ConfirmedAt != null), ct);

    public async Task<List<ParkReceiptFact>> ListAttemptParkReceiptsAsync(AgentTask task, CancellationToken ct)
    {
        var rows = await db.AgentTaskParks.AsNoTracking()
            .Where(p => p.TaskId == task.Id && p.Attempt == task.Attempt)
            .Select(p => new { p.RunnerSeatReleaseId, p.PublicationReceiptId, p.State })
            .ToListAsync(ct);
        return rows.Select(p => new ParkReceiptFact(p.RunnerSeatReleaseId, p.PublicationReceiptId, p.State)).ToList();
    }

    public Task<Guid?> FindSeatReleaseSessionAsync(Guid? releaseId, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == releaseId).Select(r => (Guid?)r.SessionId).SingleOrDefaultAsync(ct);

    public Task<AgentTaskPark?> FindContinuationParkAsync(AgentTask task, Guid? answerReleaseId, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().FirstOrDefaultAsync(p =>
            p.TaskId == task.Id && p.Attempt == task.Attempt
            && p.RunnerSeatReleaseId == answerReleaseId && p.PublicationReceiptId != null
            && (p.State == AgentTaskParkState.ResumePending || p.State == AgentTaskParkState.Parked), ct);

    public Task MarkParkResumedAsync(
        AgentTaskPark continuation, int resumedAttempt, Guid? resumeAnswerId, DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == continuation.Id && p.PublicationReceiptId != null
                && (p.State == AgentTaskParkState.ResumePending || p.State == AgentTaskParkState.Parked))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, AgentTaskParkState.Resumed)
                .SetProperty(p => p.ResumeAttempt, resumedAttempt)
                .SetProperty(p => p.ResumeInputEventId, resumeAnswerId)
                .SetProperty(p => p.ResumedAt, now)
                .SetProperty(p => p.ReasonCode, "park_resumed")
                .SetProperty(p => p.Revision, p => p.Revision + 1)
                .SetProperty(p => p.UpdatedAt, now), ct);

    public Task<bool> HasPoolReservationAsync(Guid id, CancellationToken ct) =>
        PoolDelegateReleaseQueries.Reservations(db).AnyAsync(p => p.AgentId == id, ct);

    public Task<AgentTask?> FindOtherOpenTaskAsync(Guid id, Guid exceptTaskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == id
                && t.Id != exceptTaskId
                && (t.Status == AgentTaskStatus.Queued
                    || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked))
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public async Task<List<AgentTaskCardScopeRow>> ListCardScopeRowsAsync(List<Guid> cardIds, CancellationToken ct)
    {
        var rows = await db.Cards.AsNoTracking().Where(c => cardIds.Contains(c.Id))
            .Select(c => new
            {
                c.Id,
                c.Identifier,
                c.BoardId,
                BoardName = c.Board.Name,
                ProjectId = c.Board.ProjectId,
                ProjectName = c.Board.Project.Name,
            })
            .ToListAsync(ct);
        return rows.Select(row => new AgentTaskCardScopeRow(
            row.Id, row.Identifier, row.BoardId, row.BoardName, row.ProjectId, row.ProjectName)).ToList();
    }

    public async Task<AgentTaskBoardScopeRow?> FindBoardScopeRowAsync(Guid requestedBoard, CancellationToken ct)
    {
        var extra = await db.Boards.AsNoTracking().Where(b => b.Id == requestedBoard)
            .Select(b => new { b.Id, b.Name, b.ProjectId, ProjectName = b.Project.Name })
            .FirstOrDefaultAsync(ct);
        return extra is null ? null : new AgentTaskBoardScopeRow(extra.Id, extra.Name, extra.ProjectId, extra.ProjectName);
    }

    public async Task<List<AgentTaskProjectNameRow>> ListProjectNamesAsync(List<Guid> projectIds, CancellationToken ct)
    {
        var rows = await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name }).ToListAsync(ct);
        return rows.Select(row => new AgentTaskProjectNameRow(row.Id, row.Name)).ToList();
    }

    public async Task<List<(Guid Id, string? EffectiveModelId)>> ListEffectiveModelsAsync(List<Guid> ids, CancellationToken ct)
    {
        var rows = await db.AgentSessions.AsNoTracking().Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.EffectiveModelId }).ToListAsync(ct);
        return rows.Select(row => (row.Id, row.EffectiveModelId)).ToList();
    }

    public async Task<(bool IsPoolDelegate, Guid? TuiProfileId)?> FindAgentPoolProfileAsync(Guid pinnedId, CancellationToken ct)
    {
        var pinned = await db.Agents.AsNoTracking().Where(a => a.Id == pinnedId)
            .Select(a => new { a.IsPoolDelegate, a.TuiProfileId }).FirstOrDefaultAsync(ct);
        return pinned is null ? null : (pinned.IsPoolDelegate, pinned.TuiProfileId);
    }

    public Task<List<AgentTask>> ListLaunchFailureMatchesAsync(
        string trimmed, AgentTaskKind kind, AgentTaskRole role, AgentKind agentKind, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t =>
                t.Status == AgentTaskStatus.Failed
                && (t.FailureCode == AgentTaskFailureCode.StoppedBeforeFirstPrompt
                    || t.FailureCode == AgentTaskFailureCode.AuthenticationRequired
                    || t.FailureCode == AgentTaskFailureCode.CompletedWithoutProgress)
                && t.Kind == kind
                && t.Role == role
                && t.AgentKind == agentKind
                && t.Goal == trimmed)
            .OrderByDescending(t => t.CompletedAt)
            .ToListAsync(ct);

    public Task<bool> SessionExistsAsync(Guid parentSession, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == parentSession, ct);

    public async Task<long> NextQueuedSequenceAsync(Guid parentSession, CancellationToken ct) =>
        (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == parentSession).MaxAsync(m => (long?)m.Sequence, ct) ?? 0) + 1;

    public async Task<List<RunningWriterRow>> ListRunningWritersAsync(Guid taskId, CancellationToken ct)
    {
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id != taskId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.Workspace != WorkspaceMode.ReadOnly)
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new { t.Id, t.Title, t.WorkingDirectory, t.RepoPath, t.Scope, t.Workspace, t.WorktreeBranch })
            .ToListAsync(ct);
        return rows.Select(t => new RunningWriterRow(t.Id, t.Title, t.WorkingDirectory, t.RepoPath, t.Scope, t.Workspace, t.WorktreeBranch)).ToList();
    }

    private IQueryable<AgentTask> ScopedTasks(TaskLookupScope scope) => scope.Kind switch
    {
        TaskLookupKind.ChildOfTask => db.AgentTasks.AsNoTracking().Where(t => t.ParentTaskId == scope.Id),
        TaskLookupKind.ChildOfSession => db.AgentTasks.AsNoTracking().Where(t => t.ParentSessionId == scope.Id),
        _ => db.AgentTasks.AsNoTracking(),
    };

    private IQueryable<AgentTaskEvent> SettlementEvents(Guid taskId, AgentTaskEventType eventType, DateTime completedAt) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId && e.Type == eventType && e.At == completedAt);

    private static string FallbackCaller(string file, string member)
    {
        var name = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var source = DbCommandMetrics.TagSegment(name);
        var caller = DbCommandMetrics.TagSegment(member);
        return source[..Math.Min(source.Length, 20)] + "." + caller[..Math.Min(caller.Length, 20)];
    }
}
