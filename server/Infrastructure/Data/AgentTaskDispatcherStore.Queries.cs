using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class AgentTaskDispatcherStore
{
    public Task<List<Guid>> ListReadyWorktreeTaskIdsAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Queued && t.Workspace == WorkspaceMode.Worktree)
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).Select(t => t.Id).Take(8).ToListAsync(ct);

    public Task<int> CountLocalActiveTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(AgentTaskRoles.NotSpecialist)
            .CountAsync(
                t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                    && !t.CapacityWaitRetained
                    && (t.RunnerId == null || t.RunnerId == ""),
                ct);

    public async Task ExpireOptionalWorkSkipLockedAsync(DateTime expiredAt, CancellationToken ct)
    {
        // Guid.NewGuid() stays inside the setter so each canceled row gets its own token.
        var expiring = db.AgentTasks.FromSqlInterpolated($"""
                SELECT * FROM "AgentTasks"
                WHERE "Status" = {(int)AgentTaskStatus.Queued} AND "ExecutionDeadlineAt" <= {expiredAt}
                FOR UPDATE SKIP LOCKED
                """).Where(AgentTaskRoles.OptionalWork).Select(t => t.Id);
        await db.AgentTasks.Where(t => expiring.Contains(t.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled)
                .SetProperty(t => t.CompletedAt, expiredAt)
                .SetProperty(t => t.FailureReason, "Optional work expired before execution.")
                .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()), ct);
    }

    public async Task<List<AdmissionQueueRow>> ListAdmissionQueueAsync(CancellationToken ct)
    {
        var queueSnapshot = await (
            from task in db.AgentTasks
            where task.Status == AgentTaskStatus.Queued
            join retry in db.AgentTaskAdmissionRetries
                on new { TaskId = task.Id, Revision = task.ConcurrencyToken } equals new { retry.TaskId, retry.Revision }
                into faults
            from fault in faults.DefaultIfEmpty()
            orderby task.CreatedAt
            select new { Task = task, Fault = fault }).ToListAsync(ct);
        return queueSnapshot.Select(row => new AdmissionQueueRow(row.Task, row.Fault)).ToList();
    }

    public Task<bool> AnyRetainedCapacityWaitAsync(CancellationToken ct) =>
        db.AgentTasks.AnyAsync(
            t => t.CapacityWaitRetained && t.Status == AgentTaskStatus.Working && t.CapacityWaitId != null, ct);

    public async Task<List<BusyScopeRow>> ListBusyScopeHoldersAsync(CancellationToken ct)
    {
        var rows = await db.AgentTasks
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.Workspace != WorkspaceMode.ReadOnly)
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new
            {
                t.Id, t.Title, t.WorkingDirectory, t.RepoPath, t.Scope, t.Workspace, t.WorktreeBranch,
            })
            .ToListAsync(ct);
        return rows.Select(s => new BusyScopeRow(
            s.Id, s.Title, s.RepoPath, s.WorkingDirectory, s.Scope, s.Workspace, s.WorktreeBranch)).ToList();
    }

    public Task<List<AgentTask>> ListReturningCapacityTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.CapacityWaitRetained
                && t.Status == AgentTaskStatus.Working
                && t.CapacityWaitId != null)
            .OrderBy(t => t.CreatedAt)
            .ToListAsync(ct);

    public Task<int> CountRunnerCountedTasksAsync(string runnerId, CancellationToken ct) =>
        db.AgentTasks
            .Where(AgentTaskRoles.NotSpecialist)
            .CountAsync(t => t.RunnerId == runnerId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && !t.CapacityWaitRetained, ct);

    public Task<int> DeferDispatchNotBeforeAsync(Guid taskId, Guid token, DateTime retryAt, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Id == taskId && t.Status == AgentTaskStatus.Queued
                && t.ConcurrencyToken == token)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DispatchNotBeforeAt, retryAt), ct);

    public Task<List<string>> ListMirrorOwnerStoreIdsAsync(
        Guid taskId, int attempt, string runnerId, Guid preparationId, string? branch, string? baseSha, string? path, CancellationToken ct) =>
        db.TaskWorktreeMirrorBindings.AsNoTracking().Where(b => b.TaskId == taskId
                && b.Attempt == attempt && b.RunnerId == runnerId && b.PreparationId != Guid.Empty
                && b.PreparationId == preparationId
                && b.SourceFullRef == "refs/heads/" + branch
                && b.CreationBaselineSha == baseSha
                && (b.BindingId != Guid.Empty && b.WorktreePath == path
                    || b.BindingId == Guid.Empty && b.WorktreePath == ""))
            .Select(b => b.RunnerStoreId).Take(2).ToListAsync(ct);

    public Task<bool> TaskRowExistsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.Id == taskId, ct);

    public Task<List<RunnerSeatRow>> ListRunnerSeatsAsync(string runnerId, bool excludeRetainedSessions, CancellationToken ct) =>
        db.AgentSessions.Where(
            s => s.RunnerId == runnerId
                && (!excludeRetainedSessions || !db.AgentTasks.Any(t =>
                    t.AgentSessionId == s.Id && t.RunnerId == runnerId
                    && t.Status == AgentTaskStatus.Working && t.CapacityWaitRetained))
                && (s.Status == SessionStatus.Created
                    || s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping))
            // All seats count. Only name a non-standing seat with no open task and
            // a Failed or Canceled latest owner (same order as FailedTaskSessionOwnership).
            .Select(s => new RunnerSeatRow(s.Id, s.StandingAgentId == null
                && !db.AgentTasks.Any(t => t.AgentSessionId == s.Id
                    && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
                && db.AgentTasks.Where(t => t.AgentSessionId == s.Id)
                    .OrderByDescending(t => t.DispatchedAt ?? t.CreatedAt).ThenByDescending(t => t.CreatedAt)
                    .ThenByDescending(t => t.Id)
                    .Select(t => (t.Status == AgentTaskStatus.Failed || t.Status == AgentTaskStatus.Canceled)
                        && !db.Agents.Any(a => a.Id == t.AgentId && (!a.IsPoolDelegate || a.AlwaysOn
                            || a.BoardId != null || a.StandingSpecialistRole != null || a.StandingSpecialistOwnerId != null)))
                    .FirstOrDefault()))
            .ToListAsync(ct);

    public Task<int> CountPendingLaunchTasksAsync(string runnerId, Guid exceptTaskId, CancellationToken ct) =>
        db.AgentTasks.CountAsync(
            t => t.Id != exceptTaskId
                && t.RunnerId == runnerId
                && t.Status == AgentTaskStatus.Queued
                && t.AgentSessionId == null
                && t.RemoteWorktreePath != null,
            ct);

    public Task<bool> TaskHasParkAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskParks.AnyAsync(p => p.TaskId == taskId, ct);

    // Serialize the hold with readiness updates, but allow the preparer's concurrent binding
    // insert to hold its foreign-key KEY SHARE lock without making SKIP LOCKED lose the event.
    public Task<AgentTask?> ReadQueuedTaskSkipLockedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR NO KEY UPDATE SKIP LOCKED")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public async Task<List<HoldEventRow>> ListHoldEventsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct)
    {
        var rows = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => taskIds.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Held
                    || e.Type == AgentTaskEventType.HeldAged
                    || e.Type == AgentTaskEventType.Dispatched))
            .Select(e => new { e.AgentTaskId, e.At, e.Id, e.Type, e.Detail })
            .ToListAsync(ct);
        return rows.Select(e => new HoldEventRow(e.AgentTaskId, e.At, e.Id, e.Type, e.Detail)).ToList();
    }

    public async Task<List<RunningLandRow>> ListRunningLandRequestsAsync(CancellationToken ct)
    {
        var running = await (
            from request in db.AgentTaskLandRequests.AsNoTracking()
            join holder in db.AgentTasks.AsNoTracking() on request.TaskId equals holder.Id
            where request.IsPending && request.State == LandRequestState.Running
            select new { request, holder }).ToListAsync(ct);
        return running.Select(x => new RunningLandRow(x.holder, x.request)).ToList();
    }

    /// <summary>One statement, so the request and the operation are read at the same moment.</summary>
    public Task<LandProgressRow?> FindLandProgressAsync(Guid taskId, CancellationToken ct) => (
        from task in db.AgentTasks.AsNoTracking()
        where task.Id == taskId
        join r in db.AgentTaskLandRequests.AsNoTracking() on task.CurrentLandRequestId equals r.Id into requests
        from request in requests.DefaultIfEmpty()
        join l in db.AgentTaskLandings.AsNoTracking() on task.ActiveLandingId equals l.Id into landings
        from landing in landings.DefaultIfEmpty()
        select new LandProgressRow(
            request != null && request.IsPending && request.State == LandRequestState.Running, request!.LastAttemptAt)
        {
            Phase = (LandPhase?)landing!.Phase,
            CreatedAt = (DateTime?)landing.CreatedAt,
            UpdatedAt = (DateTime?)landing.UpdatedAt,
            RebaseStartedAt = landing.RebaseStartedAt,
            PreparedAt = landing.PreparedAt,
            VerificationStartedAt = landing.VerificationStartedAt,
            VerifiedAt = landing.VerifiedAt,
            PushStartedAt = landing.PushStartedAt,
            CanonicalAdvanceStartedAt = landing.CanonicalAdvanceStartedAt,
            CleanupStartedAt = landing.CleanupStartedAt,
        }).SingleOrDefaultAsync(ct);

    public Task<AgentTask?> FindParkedPinnedTaskAsync(Guid agentId, Guid exceptTaskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == agentId
                && t.Id != exceptTaskId
                && (t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked))
            .OrderByDescending(t => t.DispatchedAt)
            .ThenByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<AgentTask?> FindBusyStandingTaskAsync(
        Guid agentId, Guid exceptTaskId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == agentId
                && t.Id != exceptTaskId
                && t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked))
            .OrderByDescending(t => t.DispatchedAt)
            .ThenByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<CapacityRecoveryWait?> FindUnfinishedCapacityWaitAsync(Guid taskId, AgentKind kind, CancellationToken ct)
    {
        var key = $"task:{taskId:N}";
        return db.CapacityRecoveryWaits.AsNoTracking().FirstOrDefaultAsync(
            w => (w.TaskId == taskId || w.ConsumerKey == key)
                && w.ExecutionKind == kind
                && w.State != CapacityRecoveryWaitState.Progressed
                && w.State != CapacityRecoveryWaitState.Canceled
                && w.State != CapacityRecoveryWaitState.Superseded
                && w.State != CapacityRecoveryWaitState.Exhausted,
            ct);
    }

    public Task<CapacityRecoveryProviderState?> FindCapacityProviderAsync(AgentKind kind, CancellationToken ct) =>
        db.Set<CapacityRecoveryProviderState>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Kind == kind, ct);

    public Task<List<AgentTask>> ListRoutingBlockedTasksAsync(string exhaustedPrefix, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Status == AgentTaskStatus.Blocked
                && (t.Complexity != null || t.RoutingPinId != null)
                && t.FailureReason != null
                && t.FailureReason.StartsWith(exhaustedPrefix))
            .ToListAsync(ct);

    public async Task<Dictionary<Guid, int>> CountReroutedEventsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0)
            return new Dictionary<Guid, int>();
        var rows = await db.AgentTaskEvents
            .Where(e => taskIds.Contains(e.AgentTaskId) && e.Type == AgentTaskEventType.Rerouted)
            .GroupBy(e => e.AgentTaskId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(ct);
        return rows.ToDictionary(x => x.Key, x => x.Count);
    }

    public Task<List<AgentTask>> ListEscalatableRunningTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.DispatchedAt != null && t.AgentSessionId != null
                // CARD-2798: a dead row has not stalled. The dead-session sweep owns its task, and asks the runner.
                && !db.AgentSessions.Any(s => s.Id == t.AgentSessionId
                    && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed)))
            .ToListAsync(ct);

    public Task<AgentTask> RequireTrackedTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FirstAsync(t => t.Id == taskId, ct);

    public Task<List<AgentTask>> ListDeliverySuspectsAsync(DateTime cutoff, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Status == AgentTaskStatus.Dispatched
                && t.DispatchedAt != null && t.DispatchedAt <= cutoff
                && t.AgentSessionId != null)
            .ToListAsync(ct);

    public async Task<List<DeliverySessionSnap>> ListDeliverySessionSnapsAsync(
        IReadOnlyList<Guid> sessionIds, CancellationToken ct)
    {
        var rows = await db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new
            {
                s.Id,
                s.Status,
                s.LaunchResumedAt,
                s.GrokRulesState,
                s.FailureReason,
                s.EndedAt,
                s.StartedAt,
                s.RunnerId,
            })
            .ToListAsync(ct);
        return rows.Select(s => new DeliverySessionSnap(
            s.Id, s.Status, s.LaunchResumedAt, s.GrokRulesState, s.FailureReason, s.EndedAt, s.StartedAt, s.RunnerId))
            .ToList();
    }

    public async Task<DeliveryBriefRow?> FindDeliveryBriefAsync(
        Guid sessionId, DateTime? dispatchedAt, string marker, CancellationToken ct)
    {
        var row = await db.SessionQueuedMessages
            .AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Delegation
                && (dispatchedAt == null || m.CreatedAt >= dispatchedAt)
                && m.Body.Contains(marker))
            .OrderBy(m => m.Sequence)
            .Select(m => new
            {
                m.Id,
                m.CreatedAt,
                m.Status,
                m.DeliveryAttempts,
                m.SentAt,
                m.CanceledAt,
                m.LastDeliveryStartedAt,
                m.DeliveryVerdict,
                m.Body,
            })
            .FirstOrDefaultAsync(ct);
        return row is null
            ? null
            : new DeliveryBriefRow(
                row.Id, row.CreatedAt, row.Status, row.DeliveryAttempts, row.SentAt, row.CanceledAt,
                row.LastDeliveryStartedAt, row.DeliveryVerdict, row.Body);
    }

    public async Task<List<UncorrelatedIncidentRow>> ListUncorrelatedIncidentsAsync(Guid sessionId, CancellationToken ct)
    {
        var rows = await db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated)
            .Select(i => new { i.SessionId, i.CreatedAt })
            .ToListAsync(ct);
        return rows.Select(i => new UncorrelatedIncidentRow(i.SessionId, i.CreatedAt)).ToList();
    }

    public Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentTaskLandNotification> RequireLandNotificationAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == notificationId, ct);

    public Task<bool> HasWorkingActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        // Kind and prefix literals match TranscriptKinds. Persistence does not reference that assembly.
        db.TranscriptEntries.AsNoTracking().AnyAsync(t =>
            t.AgentSessionId == sessionId
            && t.Timestamp != null
            && t.Timestamp >= since
            && t.Kind != "TurnEnd"
            && t.Kind != "TurnTitle"
            && t.Kind != "SessionRestartBoundary"
            && t.Kind != "QueuedUserPrompt"
            && t.Kind != "QueueEnqueue"
            && t.Kind != "QueueDequeue"
            && t.Kind != "QueueRemove"
            && t.Kind != "CompactBoundary"
            && !(t.Kind == "UserPrompt"
                && t.Text != null
                && (t.Text.StartsWith("<command-name>")
                    || t.Text.StartsWith("<local-command-stdout>")
                    || t.Text.StartsWith("This session is being continued from a previous conversation")
                    || ((t.Text.StartsWith("<system-reminder>")
                            || t.Text.StartsWith("<artifact-content-authored-by-others/>"))
                        && t.Text.IndexOf("This session is being continued from a previous conversation") > 0
                        && t.Text.IndexOf("This session is being continued from a previous conversation") <= 512)
                    || t.Text.StartsWith("[Request interrupted"))),
            ct);

    public async Task<SessionClockRow?> ReadSessionClockAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Status, s.StartedAt })
            .FirstOrDefaultAsync(ct);
        return session is null ? null : new SessionClockRow(session.Status, session.StartedAt);
    }

    public Task<string?> SessionRunnerIdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => s.RunnerId)
            .FirstOrDefaultAsync(ct);

    public Task<int> ClaimCheckScheduleAsync(
        Guid taskId, DateTime? seenNextCheckAt, int seenCheckCount, DateTime? nextCheckAt, int checkCount,
        CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Id == taskId
                && t.NextCheckAt == seenNextCheckAt
                && t.CheckCount == seenCheckCount)
            .ExecuteUpdateAsync(
                s => s.SetProperty(t => t.NextCheckAt, nextCheckAt)
                      .SetProperty(t => t.CheckCount, checkCount),
                ct);

    public Task<bool> CallerSessionIsListeningAsync(Guid parentSessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(
            s => s.Id == parentSessionId
                && (s.Status == SessionStatus.Created
                    || s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running),
            ct);

    public Task<List<TaskPopulationRow>> ListDispatchPopulationAsync(CancellationToken ct) =>
        ReadDispatchPopulationAsync(db, ct);

    // Read under the parallel admission lock. DispatchConcurrencyPolicy counts these three states and no other, so a
    // finished task is never loaded.
    internal static async Task<List<TaskPopulationRow>> ReadDispatchPopulationAsync(AppDbContext db, CancellationToken ct)
    {
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Queued
                || t.Status == AgentTaskStatus.Dispatched
                || t.Status == AgentTaskStatus.Working)
            .Select(t => new
            {
                t.Id,
                t.ProjectId,
                t.Role,
                t.Status,
                t.CreatedAt,
                t.CapacityWaitRetained,
                t.Title,
            })
            .ToListAsync(ct);
        return rows.Select(row => new TaskPopulationRow(
            row.Id,
            row.ProjectId,
            row.Role,
            row.Status,
            row.CreatedAt,
            row.CapacityWaitRetained,
            row.Title)).ToList();
    }

    public async Task<AgentTask?> LockPreviousTokenOwnerAsync(Guid sessionId, Guid claimedId, CancellationToken ct)
    {
        var previousId = await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Id != claimedId && t.TokenHash != null)
            .OrderByDescending(t => t.DispatchedAt)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct);
        if (previousId is not Guid id)
            return null;
        return await db.AgentTasks
            .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE")
            .FirstOrDefaultAsync(ct);
    }

    public Task<Guid?> StandingSpecialistOwnerIdAsync(Guid physicalAgentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == physicalAgentId)
            .Select(a => a.StandingSpecialistOwnerId).SingleOrDefaultAsync(ct);

    public Task<Agent?> LockAgentForUpdateAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.FromSqlInterpolated($"SELECT * FROM \"Agents\" WHERE \"Id\" = {agentId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<AgentTask?> ClaimQueuedTaskSkipLockedAsync(
        Guid taskId, Guid concurrencyToken, DateTime claimTime, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE SKIP LOCKED")
            .FirstOrDefaultAsync(t => t.Status == AgentTaskStatus.Queued
                && t.ConcurrencyToken == concurrencyToken
                && !db.AgentTaskAdmissionRetries.Any(r => r.TaskId == t.Id && r.Revision == t.ConcurrencyToken
                    && (r.TerminalReason != null || r.NextAttemptAt > claimTime)), ct);

    public Task<AgentTaskEvent?> FindPendingCheckoutWarningsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.SingleOrDefaultAsync(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Created && e.AgentSessionId == null && e.InputBody != null, ct);

    public Task<int> CancelExpiredOptionalWorkAsync(
        Guid taskId, DateTime expiredAt, Guid expiryToken, CancellationToken ct) =>
        db.AgentTasks.Where(AgentTaskRoles.OptionalWork)
            .Where(t => t.Id == taskId && t.Status == AgentTaskStatus.Queued && t.ExecutionDeadlineAt <= expiredAt)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled)
                .SetProperty(t => t.CompletedAt, expiredAt)
                .SetProperty(t => t.FailureReason, "Optional work expired before execution.")
                .SetProperty(t => t.ConcurrencyToken, expiryToken), ct);

    public Task<int> StampParkResumeSessionAsync(
        Guid taskId, int previousAttempt, Guid? releaseId, Guid resumeSessionId, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.TaskId == taskId
                && p.Attempt == previousAttempt
                && p.RunnerSeatReleaseId == releaseId
                && p.PublicationReceiptId != null
                && p.State == AgentTaskParkState.Resumed
                && p.ResumeSessionId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ResumeSessionId, resumeSessionId), ct);

    public Task<int> FailArm2ConditionalAsync(
        Guid taskId, Guid token, Guid? sessionId, DateTime? dispatchedAt, long? repliedAtSequence,
        string reason, DateTime now, Guid newToken, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Id == taskId
                && t.Status == AgentTaskStatus.Dispatched
                && t.ConcurrencyToken == token
                && t.AgentSessionId == sessionId
                && t.DispatchedAt == dispatchedAt
                && t.RepliedAtSequence == repliedAtSequence)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, AgentTaskStatus.Failed)
                .SetProperty(t => t.FailureReason, reason)
                .SetProperty(t => t.CompletedAt, now)
                .SetProperty(t => t.ConcurrencyToken, newToken), ct);

    public Task<int> FailNeverStartedConditionalAsync(
        Guid taskId, AgentTaskStatus capturedStatus, Guid capturedToken, Guid? capturedSessionId, int capturedAttempt,
        string reason, DateTime now, Guid newToken, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Id == taskId
                && t.Status == capturedStatus
                && t.ConcurrencyToken == capturedToken
                && t.AgentSessionId == capturedSessionId
                && t.Attempt == capturedAttempt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, AgentTaskStatus.Failed)
                .SetProperty(t => t.FailureReason, reason)
                .SetProperty(t => t.FailureCode, (AgentTaskFailureCode?)null)
                .SetProperty(t => t.CompletedAt, now)
                .SetProperty(t => t.ConcurrencyToken, newToken)
                .SetProperty(t => t.AgentSessionId, capturedSessionId)
                .SetProperty(t => t.Attempt, capturedAttempt), ct);

    public Task<bool> CancelSettledSubjectCheckAsync(Guid sessionId, DateTime utcNow, CancellationToken ct) =>
        SettledSubjectCheck.TryCancelAsync(db, sessionId, utcNow, ct);

    public Task<AgentSession?> LockSessionForUpdateUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated(
            $"SELECT * FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<List<AgentTask>> ListDeadSessionCandidatesAsync(string deadSessionPrefix, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                || (t.Status == AgentTaskStatus.Blocked && t.AgentSessionId != null
                    && AgentTaskRoles.Specialists.Contains(t.Role)
                    && (t.Role != StandingSpecialistSeats.Role || string.IsNullOrEmpty(t.Result)))
                || (t.Status == AgentTaskStatus.Failed
                    && t.ReplyTo == AgentTaskReplyTo.Session
                    && t.ParentSessionId != null
                    && t.CompletionNoteQueuedAt == null
                    && t.FailureReason != null
                    && t.FailureReason.StartsWith(deadSessionPrefix)))
            .OrderBy(t => t.Id)
            .ToListAsync(ct);

    public async Task<List<DeadSessionSnapshotRow>> ListDeadSessionSnapshotsAsync(
        IReadOnlyList<Guid> sessionIds, CancellationToken ct)
    {
        var rows = await db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new
            {
                s.Id, s.Status, s.EndedAt, s.FailureReason, s.TerminationSource,
                s.ExitCode, s.LaunchBlock, s.ExitSignal, s.ExitStopIntentJson, s.RunnerId, s.StartedAt,
            })
            .ToListAsync(ct);
        return rows.Select(s => new DeadSessionSnapshotRow(
            s.Id, s.Status, s.EndedAt, s.FailureReason, s.TerminationSource,
            s.ExitCode, s.LaunchBlock, s.ExitSignal, s.ExitStopIntentJson, s.RunnerId, s.StartedAt)).ToList();
    }

    public Task<bool> SessionHasTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId, ct);

    public Task<int> CountSessionTranscriptsAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.CountAsync(t => t.AgentSessionId == sessionId, ct);

    public async Task<LostCompletionNoteRow?> FindLostDeadSessionNoteAsync(Guid taskId, DateTime? completedAt, CancellationToken ct)
    {
        // Prefer the event's durable key even when the producer died before the first insert
        // or before linking a committed queue row. Only historical failures need reconstruction.
        var debt = await db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == taskId && n.Kind == LandNotificationKind.DeliveryFailure
                && n.CreatedAt == completedAt)
            .Select(n => new LostCompletionNoteRow(n.CreatedAt, n.ContentDigest, n.Id))
            .FirstOrDefaultAsync(ct);
        if (debt is not null) return debt;
        var row = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.SourceTaskId == taskId
                && m.Origin == QueuedMessageOrigin.Delegation
                && m.SourceLandNotificationId == null)
            .OrderBy(m => m.CreatedAt)
            .Select(m => new { m.CreatedAt, m.ContentDigest })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new LostCompletionNoteRow(row.CreatedAt, row.ContentDigest);
    }

    public async Task<SessionStartRow?> ReadSessionStartAsync(Guid sessionId, CancellationToken ct)
    {
        var row = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.StartedAt, s.RunnerStoreId })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new SessionStartRow(row.StartedAt, row.RunnerStoreId);
    }

    public async Task<AbsentLaunchFacts> ReadAbsentLaunchFactsAsync(
        AgentTask task, Guid sessionId, string marker, string correlationPrefix,
        string siblingInspectionPending, string siblingInspectionCapacity, string siblingIntegrationUnknown,
        IEnumerable<string> messageColumns, CancellationToken ct)
    {
        var related = db.SessionQueuedMessages.AsNoTracking().Where(m =>
            m.AgentSessionId == sessionId || m.ExecutionTaskId == task.Id || m.SourceTaskId == task.Id
            || (m.ConversationKey != null && m.ConversationKey.StartsWith(correlationPrefix))
            || m.Body.Contains(marker)
            || (m.RemoteSpillBody != null && m.RemoteSpillBody.Contains(marker)));
        // Count only as far as the refusal boundary. Include message-id custody links too.
        var rows = await db.SessionQueuedMessages.AsNoTracking().Where(m =>
                related.Select(r => r.Id).Contains(m.Id)
                || (m.RulesCoveredByMessageId != null && related.Select(r => r.Id).Contains(m.RulesCoveredByMessageId.Value)))
            .Take(2).ToListAsync(ct);
        var emptyTranscript = !await db.TranscriptEntries.AsNoTracking()
            .AnyAsync(t => t.AgentSessionId == sessionId, ct);
        // Inspection writes advisory Held events before claiming any session. Those exact
        // pre-dispatch events are not evidence of a turn; later or unknown history still is.
        var neverWorking = task.RepliedAt is null && task.RepliedAtSequence is null
            && !await db.AgentTaskEvents.AsNoTracking().AnyAsync(e => e.AgentTaskId == task.Id
                && e.Type != AgentTaskEventType.Created && e.Type != AgentTaskEventType.Dispatched
                && e.Type != AgentTaskEventType.Warning
                && !(e.Type == AgentTaskEventType.Held && task.DispatchedAt != null
                    && e.At <= task.DispatchedAt.Value
                    && (e.Detail == siblingInspectionPending
                        || e.Detail == siblingInspectionCapacity
                        || e.Detail == siblingIntegrationUnknown)), ct);
        var knownColumns = db.Model.FindEntityType(typeof(SessionQueuedMessage))?.GetProperties()
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
            .SetEquals(messageColumns);
        return new AbsentLaunchFacts(rows, knownColumns, neverWorking, emptyTranscript);
    }

    public async Task<HoldSessionFreshRow?> ReadHoldSessionFreshAsync(Guid sessionId, CancellationToken ct)
    {
        var row = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Status, s.FailureReason, s.StartedAt, s.RunnerStoreId })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new HoldSessionFreshRow(row.Status, row.FailureReason, row.StartedAt, row.RunnerStoreId);
    }

    public Task<List<AgentTask>> ListOpenClockTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.DispatchedAt != null && t.AgentSessionId != null)
            .ToListAsync(ct);

    public Task<bool> HasUnresolvedApiErrorRecoveryAsync(Guid sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking()
            .AnyAsync(r => r.AgentSessionId == sessionId && r.ResolvedAt == null, ct);

    public Task<DateTime?> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => (DateTime?)s.StartedAt).FirstOrDefaultAsync(ct);

    public Task<AgentSession?> FindSessionUntrackedSingleAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task<StallIncidentRow?> FindLatestProgressStallAsync(Guid sessionId, CancellationToken ct)
    {
        var row = await db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.TaskProgressStalled)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.CreatedAt, i.Severity })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new StallIncidentRow(row.CreatedAt, row.Severity);
    }

    public Task<bool> AgentExistsUntrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().AnyAsync(a => a.Id == agentId, ct);

    public Task<Guid?> FindAgentIdByPersistentSessionAsync(string sessionIdText, CancellationToken ct) =>
        db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<bool> ChatChannelHasAgentAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == agentId, ct);

    public Task<bool> HasProviderSignInIncidentAsync(string episodeKey, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking().AnyAsync(i =>
            i.Kind == AgentIncidentKind.ProviderSignInRequired && i.FailureReason == episodeKey, ct);

    public async Task<List<DeferredOpenTaskRow>> ListDeferredOpenTasksAsync(CancellationToken ct)
    {
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.AgentSessionId != null)
            .Select(t => new
            {
                t.Id,
                SessionId = t.AgentSessionId!.Value,
                t.Role,
                t.ReportNudgedAt,
                t.ReportNudgedSequence,
                t.RepliedAtSequence,
            })
            .ToListAsync(ct);
        return rows.Select(t => new DeferredOpenTaskRow(
            t.Id, t.SessionId, t.Role, t.ReportNudgedAt, t.ReportNudgedSequence, t.RepliedAtSequence)).ToList();
    }

    public Task<bool> TaskIsOpenAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .AnyAsync(t => t.Id == taskId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public async Task<BoundaryTranscriptRow?> FindBoundaryTranscriptAsync(
        Guid sessionId, long sequence, CancellationToken ct)
    {
        var row = await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId && e.Sequence == sequence)
            .Select(e => new { e.Sequence, e.ApiCallId, e.CreatedAt, e.Kind, e.StopReason })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new BoundaryTranscriptRow(row.Sequence, row.ApiCallId, row.CreatedAt, row.Kind, row.StopReason);
    }

    public Task<bool> HasAssistantTextAsync(
        Guid sessionId, string apiCallId, string assistantTextKind, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(
            e => e.AgentSessionId == sessionId
                && e.Kind == assistantTextKind
                && e.ApiCallId == apiCallId, ct);

    public Task<List<AgentTask>> ListDueScheduledChecksAsync(DateTime now, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.NextCheckAt != null
                && t.NextCheckAt <= now
                && t.ReplyTo == AgentTaskReplyTo.Session
                && t.ParentSessionId != null)
            .Where(AgentTaskRoles.NotSpecialist)
            .OrderBy(t => t.NextCheckAt)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListDueFailureRemindersAsync(DateTime now, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Failed
                && t.DispatchedAt == null
                && t.NextCheckAt != null
                && t.NextCheckAt <= now
                && t.ReplyTo == AgentTaskReplyTo.Session
                && t.ParentSessionId != null)
            .Where(AgentTaskRoles.NotSpecialist)
            .OrderBy(t => t.NextCheckAt)
            .ToListAsync(ct);

    public async Task<List<FailureReminderNoteRow>> ListFailureReminderNotesAsync(
        IReadOnlyList<Guid> taskIds, CancellationToken ct)
    {
        var rows = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Origin == QueuedMessageOrigin.Delegation
                && m.SourceTaskId != null
                && m.SourceLandNotificationId == null
                && taskIds.Contains(m.SourceTaskId.Value))
            .Select(m => new { m.SourceTaskId, m.Status, m.DeliveryAttempts })
            .ToListAsync(ct);
        return rows.Select(n => new FailureReminderNoteRow(n.SourceTaskId!.Value, n.Status, n.DeliveryAttempts)).ToList();
    }

    public Task<List<Guid>> ListDueDeliveryFailureIdsAsync(DateTime now, CancellationToken ct) =>
        DueDeliveryFailureIds(db, now).ToListAsync(ct);

    // Names the open states, as the land-note scan does, so that Postgres reads the open notes and not the whole table.
    // Think of a rollback when adding a state: an older server never finds a note stored in a state it does not know.
    internal static IQueryable<Guid> DueDeliveryFailureIds(AppDbContext db, DateTime now) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.Kind == LandNotificationKind.DeliveryFailure
                && (n.State == LandNotificationState.Queued
                    || n.State == LandNotificationState.RetryPending
                    || n.State == LandNotificationState.AwaitingReceipt
                    || n.State == LandNotificationState.DestinationUnavailable)
                && n.NextAttemptAt <= now)
            .OrderBy(n => n.NextAttemptAt).ThenBy(n => n.Id)
            .Select(n => n.Id).Take(128);

    public Task<List<PendingCheckNoteRow>> ListPendingUntypedCheckNotesAsync(CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Status == QueuedMessageStatus.Pending
                && m.Origin == QueuedMessageOrigin.Check
                && m.DeliveryAttempts == 0
                && !db.AgentTaskLandNotifications.Any(n =>
                    n.Id == m.SourceLandNotificationId && n.Kind == LandNotificationKind.LegacyCheckNote))
            .Select(m => new PendingCheckNoteRow(m.Id, m.AgentSessionId, m.ConversationKey, m.CreatedAt))
            .ToListAsync(ct);

    public Task<List<Guid>> ListReleasedSeatAnswerTaskIdsAsync(CancellationToken ct) =>
        ReleasedSeatAnswers.Ids(db.AgentTasks.AsNoTracking()).ToListAsync(ct);

    public Task<AgentTask> RequireTrackedTaskSingleAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleAsync(t => t.Id == taskId, ct);

    public Task<SessionQueuedMessage?> FindRulesBriefTrackedAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        db.SessionQueuedMessages.SingleOrDefaultAsync(m =>
            m.AgentSessionId == sessionId && m.SourceTaskId == taskId
            && m.Origin == QueuedMessageOrigin.Delegation, ct);

    public Task<SessionQueuedMessage?> FindReleasedAnswerReceiptAsync(
        Guid sessionId, Guid taskId, string digest, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().SingleOrDefaultAsync(m =>
            m.AgentSessionId == sessionId && m.ExecutionTaskId == taskId && m.ContentDigest == digest, ct);

    public async Task<bool> AnswerReceiptMatchesAsync(
        Guid sessionId, string body, long? baselineSequence, DateTime? deliveryStartedAt,
        int clockToleranceSeconds, CancellationToken ct)
    {
        var prompts = LandNoteReceipt.Prompts(
            db.TranscriptEntries.AsNoTracking(), sessionId, isLegacy: true, LandNotificationKind.TaskCompletion,
            baselineSequence, deliveryStartedAt, clockToleranceSeconds);
        if (prompts is null)
            return false;
        var texts = await prompts.Select(p => p.Text!).ToListAsync(ct);
        return texts.Any(text => LandNoteReceipt.IsReceipt(body, text));
    }

    public async Task<ParkedReleaseSnapshot?> FindParkedReleaseSnapshotAsync(
        Guid taskId, int attempt, Guid releaseId, CancellationToken ct)
    {
        var parked = await db.AgentTaskParks.AsNoTracking()
            .Where(p => p.TaskId == taskId && p.Attempt == attempt
                && p.RunnerSeatReleaseId == releaseId && p.PublicationReceiptId != null
                && p.SourceSha != null && p.FullRef != null)
            .Select(p => new { p.SourceSha, p.FullRef, p.SessionId })
            .FirstOrDefaultAsync(ct);
        return parked is null ? null : new ParkedReleaseSnapshot(parked.SourceSha!, parked.FullRef!, parked.SessionId);
    }

    public Task<Guid?> ReadReleasedAnswerSessionIdAsync(Guid? releaseId, CancellationToken ct) =>
        db.RunnerSeatReleases.Where(r => r.Id == releaseId)
            .Select(r => (Guid?)r.SessionId).SingleOrDefaultAsync(ct);

    public Task<bool> ReleasedAnswerReleaseConfirmedAsync(
        Guid? releaseId, Guid taskId, int attempt, CancellationToken ct) =>
        db.RunnerSeatReleases.AnyAsync(r => r.Id == releaseId
            && r.TaskId == taskId && r.Attempt == attempt
            && r.State == RunnerSeatReleaseState.Confirmed && r.ConfirmedAt != null, ct);

    public async Task<PreviousSessionBinding?> ReadPreviousSessionBindingAsync(Guid sessionId, CancellationToken ct)
    {
        var previous = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.DefinitionName, s.RunnerId, s.RunnerStoreId, s.RunnerCwd })
            .FirstOrDefaultAsync(ct);
        return previous is null ? null : new PreviousSessionBinding(
            previous.DefinitionName, previous.RunnerId, previous.RunnerStoreId, previous.RunnerCwd);
    }

    public async Task<DelegateProfileProjection?> ReadDelegateProfileAsync(Guid profileId, CancellationToken ct)
    {
        var profile = await db.AgentTuiProfiles.AsNoTracking()
            .Where(p => p.Id == profileId)
            .Select(p => new
            {
                p.Kind,
                p.IsEnabled,
                p.ActiveRevisionId,
                p.SourceDefinitionName,
                p.DisplayName,
                ModelArgumentName = p.ActiveRevision != null
                    ? p.ActiveRevision.ModelArgumentName
                    : null,
            })
            .FirstOrDefaultAsync(ct);
        return profile is null ? null : new DelegateProfileProjection(
            profile.Kind, profile.IsEnabled, profile.ActiveRevisionId, profile.SourceDefinitionName,
            profile.DisplayName, profile.ModelArgumentName);
    }

    public Task<AgentTaskPark?> FindParkedResumeAsync(
        Guid taskId, int attempt, Guid? releaseId, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().FirstOrDefaultAsync(p =>
            p.TaskId == taskId && p.Attempt == attempt
            && p.RunnerSeatReleaseId == releaseId
            && (p.State == AgentTaskParkState.Parked || p.State == AgentTaskParkState.ResumePending
                || p.State == AgentTaskParkState.Resumed), ct);

    public Task<string?> NewestWarningDetailSinceAsync(Guid taskId, DateTime since, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId
                && e.Type == AgentTaskEventType.Warning
                && e.At >= since)
            .OrderByDescending(e => e.At)
            .ThenByDescending(e => e.Id)
            .Select(e => e.Detail)
            .FirstOrDefaultAsync(ct);

    public async Task<decimal> SumRootCostUsdAsync(Guid rootId, CancellationToken ct) =>
        await db.AgentTasks.Where(t => t.RootTaskId == rootId).SumAsync(t => (decimal?)t.CostUsd, ct) ?? 0m;

    public Task<HashSet<Guid>> ListAllSessionIdsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Select(s => s.Id).ToHashSetAsync(ct);

    public Task<bool> HasWarningDetailAsync(Guid taskId, string detail, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().AnyAsync(e =>
            e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Warning && e.Detail == detail, ct);

    public Task<DateTime?> LatestDispatchOrRetryAtAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId
                && (e.Type == AgentTaskEventType.Dispatched || e.Type == AgentTaskEventType.Retried))
            .OrderByDescending(e => e.At)
            .ThenByDescending(e => e.Id)
            .Select(e => (DateTime?)e.At)
            .FirstOrDefaultAsync(ct);

    public Task<int> CountWarningsSinceAsync(Guid taskId, string detail, DateTime? after, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().CountAsync(e =>
            e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Warning
            && e.Detail == detail
            && (after == null || e.At > after), ct);

    public Task<string?> NewestHeldDetailAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Held)
            .OrderByDescending(e => e.At)
            .ThenByDescending(e => e.Id)
            .Select(e => e.Detail)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasOpenReservationAsync(Guid agentId, CancellationToken ct) =>
        PoolDelegateReleaseQueries.Reservations(db).AnyAsync(p => p.AgentId == agentId, ct);

    public Task<bool> HasRequestedAliasTaskAsync(Guid agentId, CancellationToken ct) =>
        PoolDelegateReleaseQueries.WithRequestedAlias(db).AnyAsync(t => t.AgentId == agentId, ct);

    public Task<List<Agent>> ListWarmPoolAgentsAsync(
        AgentModelLevel modelLevel, Guid? projectId, AgentKind kind, string? runnerId, CancellationToken ct) =>
        db.Agents
            .Where(a => a.IsPoolDelegate
                && a.WorkerArchivedAt == null
                && a.Status == AgentStatus.Idle
                && a.PoolIdleSince != null
                && !PoolDelegateReleaseQueries.Reservations(db).Any(p => p.AgentId == a.Id)
                && !PoolDelegateReleaseQueries.WithRequestedAlias(db).Any(t => t.AgentId == a.Id)
                && a.ModelLevel == modelLevel
                && a.PoolProjectId == projectId
                && a.Kind == kind
                && a.RunnerId == runnerId)
            .ToListAsync(ct);

    public Task<List<Guid>> ListSessionsWithEffectiveModelAsync(
        IReadOnlyList<Guid> sessionIds, string effectiveModelId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id) && s.EffectiveModelId == effectiveModelId)
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<string?> ReadProjectProviderEndpointsJsonAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.ProviderEndpointsJson)
            .FirstOrDefaultAsync(ct);

    public Task<bool> SessionHasOtherOpenTaskAsync(
        Guid agentId, Guid exceptTaskId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(
            t => t.AgentId == agentId
                && t.Id != exceptTaskId
                && t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked),
            ct);

    public Task<Guid?> PreviousSessionRootAsync(
        Guid sessionId, Guid exceptTaskId, DateTime? dispatchedBefore, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Id != exceptTaskId
                && t.DispatchedAt != null
                && t.DispatchedAt < dispatchedBefore)
            .OrderByDescending(t => t.DispatchedAt)
            .Select(t => (Guid?)t.RootTaskId)
            .FirstOrDefaultAsync(ct);

    public async Task<ReuseSessionColumns?> ReadReuseSessionColumnsAsync(Guid sessionId, CancellationToken ct)
    {
        var row = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.AgentKind, s.RunnerCwd, s.StartedAt, s.RunnerId })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new ReuseSessionColumns(row.AgentKind, row.RunnerCwd, row.StartedAt, row.RunnerId);
    }

    public Task<List<Agent>> ListUnownedPoolCandidatesAsync(CancellationToken ct) =>
        db.Agents
            .Where(a => a.IsPoolDelegate && a.WorkerArchivedAt == null && !a.AlwaysOn && a.BoardId == null
                && a.StandingSpecialistRole == null && a.StandingSpecialistOwnerId == null
                && a.Status != AgentStatus.Stopped
                && a.PoolIdleSince == null && a.PersistentSessionId != null)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, SessionStatus>> ListLiveSessionStatusesAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds as List<Guid> ?? sessionIds.ToList();
        return db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id)
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping))
            .ToDictionaryAsync(s => s.Id, s => s.Status, ct);
    }

    public async Task<List<PoolReleaseTaskRow>> ListPoolReleaseTasksAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds as List<Guid> ?? agentIds.ToList();
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId != null && ids.Contains(t.AgentId.Value))
            .Select(t => new
            {
                AgentId = t.AgentId!.Value, t.Id, t.RootTaskId, t.Status, t.Workspace, t.CompletedAt,
                t.RequestedModelAlias,
                Sourced = t.SourceLandingOperationId != null,
            })
            .ToListAsync(ct);
        return rows.Select(t => new PoolReleaseTaskRow(
            t.AgentId, t.Id, t.RootTaskId, t.Status, t.Workspace, t.CompletedAt,
            t.RequestedModelAlias, t.Sourced)).ToList();
    }

    public Task<List<Guid>> ListIncidentAgentIdsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds as List<Guid> ?? agentIds.ToList();
        return db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId != null && ids.Contains(i.AgentId.Value))
            .Select(i => i.AgentId!.Value)
            .Distinct()
            .ToListAsync(ct);
    }

    public Task<List<Agent>> ListRetirablePoolAgentsAsync(CancellationToken ct) =>
        db.Agents
            .Where(a => a.IsPoolDelegate && a.WorkerArchivedAt == null && !a.AlwaysOn && a.BoardId == null
                && !PoolDelegateReleaseQueries.Reservations(db).Any(p => p.AgentId == a.Id)
                && a.StandingSpecialistRole == null && a.StandingSpecialistOwnerId == null
                && a.Status != AgentStatus.Stopped)
            .ToListAsync(ct);

    public Task<List<WarmPoolTaskRow>> ListWarmPoolRunnerTasksNewestFirstAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds as List<Guid> ?? agentIds.ToList();
        return db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId != null && ids.Contains(t.AgentId.Value) && t.RunnerId != null)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new WarmPoolTaskRow(t.Id, t.AgentId!.Value, t.RunnerId!, t.Status, t.SourceLandingOperationId))
            .ToListAsync(ct);
    }

    public async Task<List<UnfinishedSessionRow>> ListUnfinishedSessionsAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds as List<Guid> ?? sessionIds.ToList();
        var rows = await db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id)
                && (s.Status == SessionStatus.Created || s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping))
            .Select(s => new { s.Id, s.Status, s.StartedAt, s.RunnerId })
            .ToListAsync(ct);
        return rows.Select(s => new UnfinishedSessionRow(s.Id, s.Status, s.StartedAt, s.RunnerId)).ToList();
    }

    public Task<List<Guid>> ListBusyAgentIdsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds as List<Guid> ?? agentIds.ToList();
        return db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId != null
                && ids.Contains(t.AgentId.Value)
                && (t.Status == AgentTaskStatus.Queued
                    || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked))
            .Select(t => t.AgentId!.Value)
            .Distinct()
            .ToListAsync(ct);
    }

    public Task<List<Guid>> ListSourcedOwnerIdsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds as List<Guid> ?? agentIds.ToList();
        return db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId != null
                && ids.Contains(t.AgentId.Value)
                && t.SourceLandingOperationId != null)
            .Select(t => t.AgentId!.Value)
            .Distinct()
            .ToListAsync(ct);
    }

    public Task<Dictionary<Guid, DateTime>> LatestTranscriptAtBySessionAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds as List<Guid> ?? sessionIds.ToList();
        return db.TranscriptEntries.AsNoTracking()
            .Where(t => ids.Contains(t.AgentSessionId))
            .GroupBy(t => t.AgentSessionId)
            .Select(g => new { SessionId = g.Key, At = g.Max(t => t.CreatedAt) })
            .ToDictionaryAsync(t => t.SessionId, t => t.At, ct);
    }

    public Task<List<AgentTask>> ListTerminalSourcedTasksAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var ids = agentIds as List<Guid> ?? agentIds.ToList();
        return db.AgentTasks
            .Where(t => t.AgentId != null
                && ids.Contains(t.AgentId.Value)
                && t.SourceLandingOperationId != null
                && (t.Status == AgentTaskStatus.Succeeded
                    || t.Status == AgentTaskStatus.Failed
                    || t.Status == AgentTaskStatus.Canceled))
            .ToListAsync(ct);
    }

    public Task<List<VerificationExecution>> ListVerificationExecutionsUntrackedAsync(
        Guid taskId, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().Where(e => e.TaskId == taskId).ToListAsync(ct);

    public IQueryable<TranscriptEntry> UntrackedTranscripts() => db.TranscriptEntries.AsNoTracking();

    public Task<List<Guid>> MaterializeIdsAsync(IQueryable<Guid> query, CancellationToken ct) =>
        query.ToListAsync(ct);

    public Task<bool> HasRunnerBuildStaleIncidentAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.RunnerBuildStale, ct);
}
