using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CapacityRecoveryStore(AppDbContext db) : ICapacityRecoveryStore
{
    public IUnitOfWork Work { get; } = new EfUnitOfWork(db);

    public IStandingSessionOwnershipStore StandingOwnership { get; } = new StandingSessionOwnershipStore(db);

    // Locks.

    public Task LockSupersedeRowsAsync(Guid taskId, CancellationToken ct) =>
        db.LockTaskAndFenceAsync(taskId, ct);

    /// <summary>
    /// Transaction-scoped advisory lock. Callers must hold an explicit EF transaction;
    /// PostgreSQL otherwise treats the SELECT as its own xact and drops the lock immediately.
    /// </summary>
    public Task TakeProviderLockAsync(AgentKind kind, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            $"SELECT pg_advisory_xact_lock(hashtext('antiphon.capacity.kind.{kind}'))",
            cancellationToken: ct);

    public async Task<bool> TryTakeProviderLockAsync(AgentKind kind, CancellationToken ct)
    {
        // Stay on the EF transaction so a busy provider rolls back with the detach, and so
        // command interceptors observe the same try-lock the admission path uses.
        var key = $"antiphon.capacity.kind.{kind}";
        var acquired = await db.Database
            .SqlQueryRaw<bool>("""SELECT pg_try_advisory_xact_lock(hashtext({0})) AS "Value" """, key)
            .ToListAsync(ct);
        return acquired.Count == 1 && acquired[0];
    }

    public Task TakeCountedTaskLockAsync(CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            $"SELECT pg_advisory_xact_lock(hashtext('{ICapacityRecoveryStore.CountedTaskLockKey}'))",
            cancellationToken: ct);

    public Task<bool> TryLockMessageNoWaitAsync(Guid messageId, CancellationToken ct) =>
        TryLockLiteralNoWaitAsync(
            $"""SELECT "Id" FROM "SessionQueuedMessages" WHERE "Id" = {messageId} FOR UPDATE NOWAIT""",
            ct);

    public async Task<bool> TryLockRowNoWaitAsync(string table, Guid id, CancellationToken ct) => table switch
    {
        "AgentSessions" => await TryLockLiteralNoWaitAsync(
            $"""SELECT "Id" FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE NOWAIT""", ct),
        "Agents" => await TryLockLiteralNoWaitAsync(
            $"""SELECT "Id" FROM "Agents" WHERE "Id" = {id} FOR UPDATE NOWAIT""", ct),
        _ => throw new InvalidOperationException($"Refusing to lock table {table}."),
    };

    private async Task<bool> TryLockLiteralNoWaitAsync(FormattableString sql, CancellationToken ct)
    {
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(sql, ct);
            return true;
        }
        catch (Exception ex) when (IsLockNotAvailable(ex))
        {
            return false;
        }
    }

    public bool IsLockNotAvailable(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg && pg.SqlState == "55P03")
            {
                return true;
            }
        }

        return false;
    }

    public bool IsSaveFailure(Exception ex) => ex is DbUpdateException;

    // Tracking.

    public bool HasDirtyLaunchRows() =>
        db.ChangeTracker.Entries().Any(entry =>
            entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
            && entry.Entity is AgentTask or Agent or AgentSession);

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public void Detach(object entity) => db.Entry(entity).State = EntityState.Detached;

    // Provider state.

    public Task<CapacityRecoveryProviderState?> FindProviderStateAsync(AgentKind kind, CancellationToken ct) =>
        db.Set<CapacityRecoveryProviderState>().FirstOrDefaultAsync(s => s.Kind == kind, ct);

    public Task<CapacityRecoveryProviderState?> FindProviderStateGrantingAsync(Guid waitId, CancellationToken ct) =>
        db.Set<CapacityRecoveryProviderState>().FirstOrDefaultAsync(s => s.GrantedWaitId == waitId, ct);

    public void AddProviderState(CapacityRecoveryProviderState state) =>
        db.Set<CapacityRecoveryProviderState>().Add(state);

    // Waits.

    public Task<CapacityRecoveryWait?> FindWaitAsync(Guid waitId, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>().FirstOrDefaultAsync(w => w.Id == waitId, ct);

    public Task<CapacityRecoveryWait?> FindWaitUntrackedAsync(Guid waitId, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == waitId, ct);

    public Task<CapacityRecoveryWait?> FindUnfinishedByConsumerKeyAsync(string consumerKey, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>().FirstOrDefaultAsync(
            w => w.ConsumerKey == consumerKey
                && w.State != CapacityRecoveryWaitState.Progressed
                && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded
                && w.State != CapacityRecoveryWaitState.Exhausted,
            ct);

    public Task<CapacityRecoveryWait> SingleUnfinishedByConsumerKeyAsync(string consumerKey, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>().SingleAsync(
            w => w.ConsumerKey == consumerKey
                && w.State != CapacityRecoveryWaitState.Progressed
                && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded
                && w.State != CapacityRecoveryWaitState.Exhausted,
            ct);

    public Task<CapacityRecoveryWait?> FindUnfinishedBySessionAsync(Guid sessionId, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>().FirstOrDefaultAsync(
            w => w.SessionId == sessionId
                && w.State != CapacityRecoveryWaitState.Progressed
                && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded
                && w.State != CapacityRecoveryWaitState.Exhausted,
            ct);

    public Task<CapacityRecoveryWait?> FindCompatibilityCursorAsync(CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>().FirstOrDefaultAsync(
            w => w.ConsumerKey == ICapacityRecoveryStore.CompatibilityCursorKey, ct);

    public void AddWait(CapacityRecoveryWait wait) => db.Set<CapacityRecoveryWait>().Add(wait);

    public Task<List<CapacityRecoveryWait>> ListGrantCandidatesAsync(
        AgentKind kind, DateTime now, int cap, int batch, CancellationToken ct) =>
        WhereQueueDemandAllowsGrant(db.Set<CapacityRecoveryWait>(), cap, now)
            .Where(w => w.ExecutionKind == kind
                && (w.State == CapacityRecoveryWaitState.Ready
                    || w.State == CapacityRecoveryWaitState.ActionPending
                    || (w.State == CapacityRecoveryWaitState.Admitted && w.NeedsRevalidationGrant)))
            // A revoked handoff rejoins at its re-arm due time. Pure BlockedAt
            // FIFO lets two dead consumers alternate expiries forever, including
            // receipt-backed waits whose ActionOrdinal must not change.
            // Keep this key aligned with CapacityRecoveryPolicy.CompareGrantOrder.
            .OrderBy(w => w.OutcomeReason == "grant-expired" || w.OutcomeReason == "new-wall-wave"
                ? w.DueAt ?? w.BlockedAt
                : w.BlockedAt)
            .ThenBy(w => w.BlockedAt)
            .ThenBy(w => w.Id)
            .Take(batch)
            .ToListAsync(ct);

    public Task<List<CapacityRecoveryWait>> ListUnfinishedAgentWaitsAsync(
        Guid agentId, string key, AgentKind kind, CancellationToken ct) =>
        Unfinished(db.Set<CapacityRecoveryWait>())
            .Where(w => (w.AgentId == agentId || w.ConsumerKey == key) && w.ExecutionKind == kind)
            .ToListAsync(ct);

    public Task<List<CapacityRecoveryWait>> ListUnfinishedTaskWaitsAsync(
        Guid taskId, string key, AgentKind kind, CancellationToken ct) =>
        Unfinished(db.Set<CapacityRecoveryWait>())
            .Where(w => (w.TaskId == taskId || w.ConsumerKey == key) && w.ExecutionKind == kind)
            .ToListAsync(ct);

    public Task<List<AgentKind>> ListTaskWaitKindsAsync(Guid taskId, string key, CancellationToken ct) =>
        TaskWaits(taskId, key).AsNoTracking().Select(w => w.ExecutionKind).Distinct().OrderBy(k => k).ToListAsync(ct);

    public Task<List<CapacityRecoveryWait>> ListSupersedableTaskWaitsAsync(
        Guid taskId, string key, AgentKind kind, CancellationToken ct) =>
        Unfinished(TaskWaits(taskId, key)).Where(w => w.ExecutionKind == kind).ToListAsync(ct);

    private IQueryable<CapacityRecoveryWait> TaskWaits(Guid taskId, string key) =>
        db.CapacityRecoveryWaits.Where(w => w.TaskId == taskId || w.ConsumerKey == key);

    public Task<CapacityRecoveryWait?> FindAdmittedTaskWaitAsync(
        Guid taskId, string key, AgentKind kind, CancellationToken ct) =>
        db.CapacityRecoveryWaits.FirstOrDefaultAsync(
            w => (w.TaskId == taskId || w.ConsumerKey == key) && w.ExecutionKind == kind
                && w.State == CapacityRecoveryWaitState.Admitted, ct);

    public async Task<List<CapacityWaitKindRow>> ListOrphanCandidatesAsync(int batch, CancellationToken ct)
    {
        var rows = await OrphanedWaits().AsNoTracking()
            .OrderBy(w => w.BlockedAt).ThenBy(w => w.Id)
            .Take(batch).Select(w => new { w.Id, w.ExecutionKind }).ToListAsync(ct);
        return rows.Select(r => new CapacityWaitKindRow(r.Id, r.ExecutionKind)).ToList();
    }

    public Task<List<CapacityRecoveryWait>> ListOrphanedWaitsAsync(List<Guid> ids, CancellationToken ct) =>
        OrphanedWaits().Where(w => ids.Contains(w.Id)).ToListAsync(ct);

    public Task<AgentSession?> FindOrphanSessionAsync(CapacityRecoveryWait wait, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(
            s => wait.SessionId != null ? s.Id == wait.SessionId
                : wait.ConsumerKey == "session:" + s.Id.ToString().Replace("-", ""), ct);

    public Task<AgentTask?> FindOrphanTaskAsync(CapacityRecoveryWait wait, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(
            t => wait.TaskId != null ? t.Id == wait.TaskId
                : wait.ConsumerKey == "task:" + t.Id.ToString().Replace("-", ""), ct);

    public async Task<List<CapacityWaitKindRow>> ListStalledAdmissionsAsync(DateTime cutoff, int batch, CancellationToken ct)
    {
        var rows = await db.Set<CapacityRecoveryWait>()
            .AsNoTracking()
            .Where(w => w.State == CapacityRecoveryWaitState.Admitted
                && !w.NeedsRevalidationGrant
                && w.UpdatedAt <= cutoff)
            .OrderBy(w => w.UpdatedAt)
            .ThenBy(w => w.Id)
            .Take(batch)
            .Select(w => new { w.Id, w.ExecutionKind })
            .ToListAsync(ct);
        return rows.Select(r => new CapacityWaitKindRow(r.Id, r.ExecutionKind)).ToList();
    }

    private static IQueryable<CapacityRecoveryWait> Unfinished(IQueryable<CapacityRecoveryWait> waits) =>
        waits.Where(w => w.State != CapacityRecoveryWaitState.Progressed
            && w.State != CapacityRecoveryWaitState.Canceled
            && w.State != CapacityRecoveryWaitState.Superseded
            && w.State != CapacityRecoveryWaitState.Exhausted);

    private IQueryable<CapacityRecoveryWait> OrphanedWaits() =>
        Unfinished(db.CapacityRecoveryWaits)
            .Where(w => w.ConsumerKey != ICapacityRecoveryStore.CompatibilityCursorKey
                && (w.ConsumerKind == CapacityWaitConsumerKind.LiveSession
                    || w.ConsumerKind == CapacityWaitConsumerKind.QueuedTask
                    || w.ConsumerKind == CapacityWaitConsumerKind.RoutingBlockedTask))
            .Where(w => (w.ConsumerKind == CapacityWaitConsumerKind.LiveSession
                    && !db.AgentSessions.Any(s => (w.SessionId != null ? s.Id == w.SessionId
                            : w.ConsumerKey == "session:" + s.Id.ToString().Replace("-", ""))
                        && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed))
                || ((w.TaskId != null || w.ConsumerKind == CapacityWaitConsumerKind.QueuedTask
                        || w.ConsumerKind == CapacityWaitConsumerKind.RoutingBlockedTask)
                    && !db.AgentTasks.Any(t => (w.TaskId != null ? t.Id == w.TaskId
                            : w.ConsumerKey == "task:" + t.Id.ToString().Replace("-", ""))
                        && t.Status != AgentTaskStatus.Succeeded && t.Status != AgentTaskStatus.Failed
                        && t.Status != AgentTaskStatus.Canceled)));

    private IQueryable<CapacityRecoveryWait> WhereQueueDemandAllowsGrant(
        IQueryable<CapacityRecoveryWait> waits, int cap, DateTime now) =>
        waits.Where(w =>
            (w.ConsumerKind != CapacityWaitConsumerKind.LiveSession
                && w.ConsumerKind != CapacityWaitConsumerKind.PendingQueue)
            || w.SessionId == null
            || w.LaunchSessionId != null
            || w.LaunchReceipt != null
            || w.DispatchAttemptId != null
            || w.ConfirmedPromptSequence != null
            || w.State == CapacityRecoveryWaitState.PromptConfirmed
            || (w.TaskId != null && db.AgentTasks.Any(t => t.Id == w.TaskId
                && (t.Status == AgentTaskStatus.Queued
                    || (t.Status == AgentTaskStatus.Working && t.CapacityWaitRetained))))
            || (!(w.SelectedMessageId != null && db.SessionQueuedMessages.Any(m =>
                    m.Id == w.SelectedMessageId
                    && m.AgentSessionId == w.SessionId
                    && (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled)
                    && m.CapacityWaitId == w.Id
                    && m.CapacityRecoveryActionKey == w.ActionKey
                    && (m.Status == QueuedMessageStatus.Canceled
                        || (m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= cap))))
                && (db.SessionQueuedMessages.Any(m =>
                        m.AgentSessionId == w.SessionId
                        && m.Status == QueuedMessageStatus.Pending
                        && (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled)
                        && m.DeliveryAttempts < cap
                        && (m.HoldUntil == null || m.HoldUntil <= now)
                        && m.MaintenanceKind != RemoteControlMaintenanceKind.LegacyUnclassified
                        && (m.CapacityRecoveryActionKey == null
                            || m.CapacityRecoveryActionKey == w.ActionKey
                            || m.CapacityWaitId == w.Id)
                        && (m.DeferredFromRunAttemptId == null
                            || m.MaintenanceAcceptedStartedAt == null
                            || db.AgentSessions.Any(s => s.Id == w.SessionId
                                && s.StartedAt == m.MaintenanceAcceptedStartedAt)))
                    || (w.SelectedMessageId != null
                        && (!db.SessionQueuedMessages.Any(m => m.Id == w.SelectedMessageId)
                            || db.SessionQueuedMessages.Any(m => m.Id == w.SelectedMessageId
                                && (m.Status == QueuedMessageStatus.Sent
                                    || (m.Origin != QueuedMessageOrigin.Channel
                                        && m.Origin != QueuedMessageOrigin.Scheduled))))))));

    // Holds.

    public Task<List<ModelAvailabilityHold>> ListPendingReleasesAsync(int batch, CancellationToken ct) =>
        db.ModelAvailabilityHolds
            .Where(h => h.ClearedAt != null
                && h.ReleasePendingAt != null
                && h.ReleaseConsumedAt == null)
            .OrderBy(h => h.Id)
            .Take(batch)
            .ToListAsync(ct);

    public Task<List<CapacityRecoveryWaitHold>> ListUnacknowledgedLinksAsync(
        List<Guid> holdIds, int batch, CancellationToken ct) =>
        db.Set<CapacityRecoveryWaitHold>()
            .Where(l => holdIds.Contains(l.HoldId) && l.ReleaseAcknowledgedAt == null)
            .OrderBy(l => l.WaitId)
            .ThenBy(l => l.HoldId)
            .Take(batch)
            .ToListAsync(ct);

    public Task<int> CountUnacknowledgedLinksAsync(Guid holdId, CancellationToken ct) =>
        db.Set<CapacityRecoveryWaitHold>()
            .CountAsync(l => l.HoldId == holdId && l.ReleaseAcknowledgedAt == null, ct);

    public Task<CapacityRecoveryWaitHold?> FindLinkAsync(Guid waitId, Guid holdId, CancellationToken ct) =>
        db.Set<CapacityRecoveryWaitHold>()
            .FirstOrDefaultAsync(l => l.WaitId == waitId && l.HoldId == holdId, ct);

    public void AddLink(CapacityRecoveryWaitHold link) => db.Set<CapacityRecoveryWaitHold>().Add(link);

    public Task<ModelAvailabilityHold?> FindHoldAsync(Guid holdId, CancellationToken ct) =>
        db.ModelAvailabilityHolds.FirstOrDefaultAsync(h => h.Id == holdId, ct);

    // Queue messages.

    public Task<SessionQueuedMessage?> FindMessageAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.FirstOrDefaultAsync(m => m.Id == messageId, ct);

    public Task<SessionQueuedMessage?> FindMessageUntrackedAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, ct);

    public Task<SessionQueuedMessage?> FindOtherMessageWithActionKeyAsync(
        string actionKey, Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.FirstOrDefaultAsync(
            m => m.CapacityRecoveryActionKey == actionKey && m.Id != messageId, ct);

    public Task<List<SessionQueuedMessage>> ListMessagesWithActionKeyAsync(string actionKey, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.CapacityRecoveryActionKey == actionKey).ToListAsync(ct);

    public Task<bool> SelectedMessageIsObsoleteAsync(
        Guid selected, Guid? sessionId, CapacityRecoveryWait wait, int cap, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().AnyAsync(m =>
            m.Id == selected
            && m.AgentSessionId == sessionId
            && (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled)
            && m.CapacityWaitId == wait.Id
            && m.CapacityRecoveryActionKey == wait.ActionKey
            && (m.Status == QueuedMessageStatus.Canceled
                || (m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= cap)), ct);

    public async Task<CapacitySelectedMessageRow?> FindSelectedMessageAsync(Guid selected, CancellationToken ct)
    {
        var row = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Id == selected)
            .Select(m => new { m.Status, m.Origin })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new CapacitySelectedMessageRow(row.Status, row.Origin);
    }

    public async Task<List<CapacityQueueDemandRow>> ListDeliverableDemandAsync(
        Guid sessionId, CapacityRecoveryWait wait, DateTime now, int cap, CancellationToken ct)
    {
        var rows = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled)
                && m.DeliveryAttempts < cap
                && (m.HoldUntil == null || m.HoldUntil <= now)
                && m.MaintenanceKind != RemoteControlMaintenanceKind.LegacyUnclassified
                && (m.CapacityRecoveryActionKey == null
                    || m.CapacityRecoveryActionKey == wait.ActionKey
                    || m.CapacityWaitId == wait.Id))
            .Select(m => new { m.DeferredFromRunAttemptId, m.MaintenanceAcceptedStartedAt })
            .ToListAsync(ct);
        return rows.Select(r => new CapacityQueueDemandRow(r.DeferredFromRunAttemptId, r.MaintenanceAcceptedStartedAt)).ToList();
    }

    public Task<int> ClearObsoleteMessageSelectionAsync(
        Guid messageId, Guid waitId, string actionKey, Guid sessionId, int cap, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.Id == messageId
                && m.CapacityWaitId == waitId
                && m.CapacityRecoveryActionKey == actionKey
                && m.AgentSessionId == sessionId
                && (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled)
                && (m.Status == QueuedMessageStatus.Canceled
                    || (m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= cap)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.CapacityWaitId, (Guid?)null)
                .SetProperty(m => m.CapacityWaitVersion, (int?)null)
                .SetProperty(m => m.CapacityRecoveryActionKey, (string?)null), ct);

    // Set-based wait writes.

    public Task<int> FinishObsoleteSelectionAsync(
        CapacityRecoveryWait wait, int version, string actionKey, Guid messageId, int nextOrdinal, string nextKey,
        DateTime now, CapacityRecoveryWaitState nextState, string reason, DateTime? due, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>()
            .Where(w => w.Id == wait.Id
                && w.Version == version
                && w.ActionKey == actionKey
                && w.SelectedMessageId == messageId
                && w.State == wait.State)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.SelectedMessageId, (Guid?)null)
                .SetProperty(w => w.NeedsRevalidationGrant, false)
                .SetProperty(w => w.ActionOrdinal, nextOrdinal)
                .SetProperty(w => w.ActionKey, nextKey)
                .SetProperty(w => w.Version, wait.Version + 1)
                .SetProperty(w => w.UpdatedAt, now)
                .SetProperty(w => w.State, nextState)
                .SetProperty(w => w.Outcome, nextState.ToString())
                .SetProperty(w => w.OutcomeReason, reason)
                .SetProperty(w => w.DueAt, due), ct);

    public Task<int> SupersedeStandingWaitAsync(
        CapacityRecoveryWait wait, int version, string actionKey, DateTime now, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>()
            .Where(w => w.Id == wait.Id && w.Version == version && w.ActionKey == actionKey
                && w.State == wait.State)
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.State, CapacityRecoveryWaitState.Superseded)
                .SetProperty(w => w.Outcome, nameof(CapacityRecoveryWaitState.Superseded))
                .SetProperty(w => w.OutcomeReason, "standing-consumer-replaced")
                .SetProperty(w => w.NeedsRevalidationGrant, false)
                .SetProperty(w => w.Version, wait.Version + 1)
                .SetProperty(w => w.UpdatedAt, now), ct);

    public Task<int> MarkQueueDemandLostAsync(CapacityRecoveryWait wait, DateTime now, CancellationToken ct) =>
        db.Set<CapacityRecoveryWait>()
            .Where(w => w.Id == wait.Id
                && w.Version == wait.Version
                && w.ActionKey == wait.ActionKey
                && (w.State == CapacityRecoveryWaitState.Ready
                    || w.State == CapacityRecoveryWaitState.ActionPending
                    || (w.State == CapacityRecoveryWaitState.Admitted && w.NeedsRevalidationGrant)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(w => w.State, CapacityRecoveryWaitState.Ready)
                .SetProperty(w => w.Outcome, nameof(CapacityRecoveryWaitState.Ready))
                .SetProperty(w => w.OutcomeReason, "queue-demand-lost")
                .SetProperty(w => w.Version, wait.Version + 1)
                .SetProperty(w => w.UpdatedAt, now), ct);

    // Discovery for the obsolete-consumer passes.

    public async Task<List<CapacityObsoleteSelectionRow>> ListObsoleteQueueSelectionsAsync(
        int batch, int cap, CancellationToken ct)
    {
        var rows = await (
            from w in Unfinished(db.CapacityRecoveryWaits)
            where (w.ConsumerKind == CapacityWaitConsumerKind.LiveSession
                    || w.ConsumerKind == CapacityWaitConsumerKind.PendingQueue)
                && w.SelectedMessageId != null
                && w.LaunchSessionId == null
                && w.LaunchReceipt == null
                && w.DispatchAttemptId == null
                && w.ConfirmedPromptSequence == null
                && w.State != CapacityRecoveryWaitState.PromptConfirmed
                && (w.TaskId == null || !db.AgentTasks.Any(t => t.Id == w.TaskId
                    && (t.Status == AgentTaskStatus.Queued
                        || (t.Status == AgentTaskStatus.Working && t.CapacityWaitRetained))))
            join m in db.SessionQueuedMessages on w.SelectedMessageId equals m.Id
            where (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled)
                && m.CapacityWaitId == w.Id
                && m.CapacityRecoveryActionKey == w.ActionKey
                && (w.SessionId == null || m.AgentSessionId == w.SessionId)
                && (m.Status == QueuedMessageStatus.Canceled
                    || (m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= cap))
            orderby w.BlockedAt, w.Id
            select new
            {
                w.Id,
                w.Version,
                w.ActionKey,
                w.ExecutionKind,
                MessageId = m.Id,
                MessageSessionId = m.AgentSessionId,
                WaitSessionId = w.SessionId,
                w.BlockedAt,
                w.ConsumerKey,
            })
            .Take(batch)
            .ToListAsync(ct);
        return rows.Select(r => new CapacityObsoleteSelectionRow(
            r.Id, r.Version, r.ActionKey, r.ExecutionKind, r.MessageId, r.MessageSessionId, r.WaitSessionId,
            r.BlockedAt, r.ConsumerKey)).ToList();
    }

    public async Task<List<CapacityStandingWaitRow>> ListStandingStartWaitsAsync(CancellationToken ct)
    {
        var waits = await Unfinished(db.CapacityRecoveryWaits)
            .Where(w => w.ConsumerKind == CapacityWaitConsumerKind.StandingStart
                && w.LaunchSessionId == null
                && w.LaunchReceipt == null
                && w.DispatchAttemptId == null
                && w.SelectedMessageId == null
                && w.ConfirmedPromptSequence == null)
            .Select(w => new
            {
                w.Id,
                w.Version,
                w.ActionKey,
                w.ExecutionKind,
                w.AgentId,
                w.ConsumerKey,
                w.BlockedAt,
                w.SessionId,
                w.SessionStartedAt,
            })
            .ToListAsync(ct);
        return waits.Select(w => new CapacityStandingWaitRow(
            w.Id, w.Version, w.ActionKey, w.ExecutionKind, w.AgentId, w.ConsumerKey, w.BlockedAt, w.SessionId,
            w.SessionStartedAt)).ToList();
    }

    public async Task<List<CapacityStandingAgentRow>> ListStandingAgentPointersAsync(
        HashSet<Guid> agentIds, CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking()
            .Where(a => agentIds.Contains(a.Id) && !a.IsPoolDelegate && a.PersistentSessionId != null)
            .Select(a => new { a.Id, a.PersistentSessionId })
            .ToListAsync(ct);
        return agents.Select(a => new CapacityStandingAgentRow(a.Id, a.PersistentSessionId)).ToList();
    }

    public async Task<Dictionary<Guid, CapacityStandingSessionRow>> ListStandingSessionsAsync(
        Dictionary<Guid, Guid> pointers, CancellationToken ct)
    {
        var sessions = await db.AgentSessions.AsNoTracking()
            .Where(s => pointers.Values.Contains(s.Id))
            .Select(s => new { s.Id, s.StartedAt, s.CapacityRecoveryActionKey })
            .ToDictionaryAsync(s => s.Id, ct);
        return sessions.ToDictionary(
            pair => pair.Key,
            pair => new CapacityStandingSessionRow(pair.Value.Id, pair.Value.StartedAt, pair.Value.CapacityRecoveryActionKey));
    }

    // Owners.

    public Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession> GetSessionUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstAsync(s => s.Id == sessionId, ct);

    public Task<DateTime> GetSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => s.StartedAt)
            .FirstOrDefaultAsync(ct);

    public Task<AgentTask?> FindTaskUntrackedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<bool> HasRedeemableTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id == taskId
            && (t.Status == AgentTaskStatus.Queued
                || (t.Status == AgentTaskStatus.Working && t.CapacityWaitRetained)), ct);

    public Task<int> CountActiveLocalTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(AgentTaskRoles.NotSpecialist)
            .CountAsync(
                t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                    && !t.CapacityWaitRetained
                    && (t.RunnerId == null || t.RunnerId == ""),
                ct);

    // Compatibility pass.

    public Task<List<string>> ListCompatibilitySessionKeysAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running || s.Status == SessionStatus.Starting)
            .OrderBy(s => s.Id)
            .Select(s => "session:" + s.Id.ToString("N"))
            .ToListAsync(ct);

    public Task<List<string>> ListCompatibilityTaskKeysAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Queued
                || t.Status == AgentTaskStatus.Blocked
                || (t.Status == AgentTaskStatus.Working && t.CapacityWaitRetained))
            .OrderBy(t => t.Id)
            .Select(t => "task:" + t.Id.ToString("N"))
            .ToListAsync(ct);

    public Task<List<string>> ListCompatibilityAgentKeysAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.AlwaysOn)
            .OrderBy(a => a.Id)
            .Select(a => "agent:" + a.Id.ToString("N"))
            .ToListAsync(ct);

    public Task<ApiErrorRecovery?> FindCompatibilityWallAsync(Guid sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId
                && r.Classification == ApiErrorClassification.Wall
                && (r.ResolvedReason == ApiErrorRecoveryReasons.WallModelPaused
                    || r.ResolvedReason == ApiErrorRecoveryReasons.WallParked
                    || r.ResolvedAt == null))
            .OrderByDescending(r => r.StubSequence)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasHeldQueueAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .AnyAsync(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && m.NoteHeader == "Held"
                && (m.Origin == QueuedMessageOrigin.Channel || m.Origin == QueuedMessageOrigin.Scheduled), ct);

    // Incidents.

    public Task<bool> HasLifecycleIncidentAsync(string message, CapacityRecoveryWait wait, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(
            i => i.Kind == AgentIncidentKind.CapacityRecovery
                && i.Message == message
                && i.SessionId == wait.SessionId
                && i.AgentId == wait.AgentId, ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
