using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentTaskReplyStore"/> over one context. Each query is the one
/// <c>AgentTaskReplyService</c> ran. The review lock keeps its <c>SELECT 1 FROM "AgentTasks" … FOR UPDATE</c>
/// text. A nudge stamp opens a second context from the same options so a dirty tracker cannot swallow the id.
/// </summary>
public sealed class AgentTaskReplyStore(AppDbContext db) : IAgentTaskReplyStore
{
    public IUnitOfWork UnitOfWork { get; } = new EfUnitOfWork(db);

    public IRowLocks RowLocks { get; } = new EfRowLocks(db);

    public ISetBasedWriter SetBased { get; } = new EfSetBasedWriter(db);

    public ITaskWorkspaceContextStore WorkspaceContexts { get; } = new TaskWorkspaceContextStore(db);

    public ITranscriptUsageReader Usage { get; } = new TranscriptUsageReader(db);

    public ITaskSupervisionNoticeWriterStore SupervisionNotices { get; } = new TaskSupervisionNoticeWriterStore(db);

    public IMergeHelperOutcomeStore MergeHelpers { get; } = new MergeHelperOutcomeStore(db);

    public ITranscriptPromptSpanStore PromptSpans { get; } = new TranscriptPromptSpanStore(db);

    public ITaskReportTurnStore ReportTurns { get; } = new TaskReportTurnStore(db);

    public ICapacityRecoveryStore CapacityRecovery { get; } = new CapacityRecoveryStore(db);

    public IStageOutcomeStore StageOutcomes { get; } = new StageOutcomeStore(db);

    public IPoolDelegateReleaseStore PoolRelease { get; } = new PoolDelegateReleaseStore(db);

    public ILandCompletionFactsStore LandCompletion { get; } = new LandCompletionFactsStore(db);

    public IDeliverableBundleStore DeliverableBundles { get; } = new DeliverableBundleStore(db);

    public IAgentTaskSnapshotReader Snapshots { get; } = new AgentTaskSnapshotReader(db);

    public Task<ITransactionScope> BeginAsync(CancellationToken ct) =>
        new EfUnitOfWork(db).BeginAsync(ct, joinExisting: false);

    /// <summary>
    /// CARD-2712: the land age monitor restamps every pending land request each <c>LandSweepSeconds</c> (5 s),
    /// changing only these columns. A settlement that holds its owner's request across slow git reads lost every
    /// save to it, so task 20568cc0 never settled. Such a conflict is merged; any other moved column is a real
    /// writer, and the save gives way with the original exception.
    /// </summary>
    private static readonly HashSet<string> LandMonitorColumns =
    [
        nameof(AgentTaskLandRequest.LastEvaluatedAt), nameof(AgentTaskLandRequest.ReconciliationError),
        nameof(AgentTaskLandRequest.WarningAt), nameof(AgentTaskLandRequest.ErrorAt),
        nameof(AgentTaskLandRequest.ConcurrencyToken), nameof(AgentTaskLandRequest.LastWriterOperation),
        nameof(AgentTaskLandRequest.LastWriterToken), nameof(AgentTaskLandRequest.LastWriterAt),
    ];

    public async Task SaveAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (attempt >= 3 || !await MergeLandMonitorWritesAsync(ex, ct))
                    throw;
            }
        }
    }

    public async Task<Exception?> SaveCatchingConcurrencyAsync(CancellationToken ct)
    {
        try
        {
            await SaveAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// True when every conflicting entry is a modified land request whose database row moved only in
    /// <see cref="LandMonitorColumns"/>. Those rows then take the database values as their originals; this
    /// save's own changes stay, and the monitor's heartbeat is kept where this save did not write.
    /// </summary>
    private static async Task<bool> MergeLandMonitorWritesAsync(DbUpdateConcurrencyException ex, CancellationToken ct)
    {
        if (ex.Entries.Count == 0
            || ex.Entries.Any(e => e.Entity is not AgentTaskLandRequest || e.State != EntityState.Modified))
            return false;
        var observed = new List<(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry Entry,
            Microsoft.EntityFrameworkCore.ChangeTracking.PropertyValues Database)>();
        foreach (var entry in ex.Entries)
        {
            if (await entry.GetDatabaseValuesAsync(ct) is not { } database)
                return false;
            foreach (var property in entry.Properties)
            {
                if (!LandMonitorColumns.Contains(property.Metadata.Name)
                    && !property.Metadata.GetValueComparer().Equals(property.OriginalValue, database[property.Metadata]))
                    return false;
            }
            observed.Add((entry, database));
        }

        foreach (var (entry, database) in observed)
        {
            foreach (var property in entry.Properties)
            {
                var stored = database[property.Metadata];
                var modified = property.IsModified;
                property.OriginalValue = stored;
                if (modified)
                    continue;
                property.CurrentValue = stored;
                property.IsModified = false;
            }
        }
        return true;
    }

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);

    public void AddNotification(AgentTaskLandNotification notification) => db.AgentTaskLandNotifications.Add(notification);

    public void AddStageOutcome(StageOutcome outcome) => db.StageOutcomes.Add(outcome);

    public void AddSyncDebt(AgentTaskSyncDebt debt) => db.AgentTaskSyncDebts.Add(debt);

    public void RemoveEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Remove(taskEvent);

    public void RemoveAgent(Agent agent) => db.Agents.Remove(agent);

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public void SetRuntimeActionFence(Guid taskId, int attempt, Guid sessionId, DateTime generation) =>
        db.RuntimeActionTaskFence = new AppDbContext.ActionTaskFence(taskId, attempt, sessionId, generation);

    public void EnsureRuntimeActionFence(Guid taskId, int attempt, Guid sessionId, DateTime generation) =>
        db.RuntimeActionTaskFence ??= new AppDbContext.ActionTaskFence(taskId, attempt, sessionId, generation);

    internal AppDbContext Context => db;

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, FallbackCaller(callerFile, callerMember)))[sessionId];

    public Task ApplySuccessorFenceAsync(AgentTask task, DateTime now, CancellationToken ct) =>
        TaskSuccessorFence.ApplyAsync(db, task, now, ct);

    public Task<long?> FindActionBoundaryAsync(Guid sessionId, long sequence, CancellationToken ct) =>
        TranscriptTurnWindow.FindActionBoundaryAsync(db, sessionId, sequence, ct);

    public Task LockTaskForUpdateAsync(Guid taskId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE", ct);

    public Task<int> ClearQueueHoldAsync(Guid messageId, CancellationToken ct) =>
        SetBased.UpdateAsync<SessionQueuedMessage>(
            m => m.Id == messageId,
            [ColumnValue<SessionQueuedMessage>.Of(m => m.HoldUntil, (DateTime?)null)],
            ct);

    public async Task StampNudgeIsolatedAsync(AgentTask task, Guid? createdId, DateTime now, long? boundarySequence, CancellationToken ct)
    {
        var options = db.GetService<IDbContextOptions>() as DbContextOptions<AppDbContext>
            ?? throw new InvalidOperationException(
                "AppDbContext is not configured with DbContextOptions<AppDbContext>.");
        await using var isolated = new AppDbContext(options);
        var row = await isolated.AgentTasks.SingleAsync(t => t.Id == task.Id, ct);
        row.ReportNudgedAt ??= now;
        if (boundarySequence is long seq)
            row.ReportNudgedSequence ??= seq;
        if (createdId is null)
        {
            createdId = await isolated.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.AgentSessionId == task.AgentSessionId
                    && m.Origin == QueuedMessageOrigin.Delegation)
                .OrderByDescending(m => m.CreatedAt)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(ct);
        }

        if (createdId is Guid messageId)
        {
            row.ReportNudgeMessageId = messageId;
            task.ReportNudgeMessageId = messageId;
        }

        row.ConcurrencyToken = Guid.NewGuid();
        task.ReportNudgedAt = row.ReportNudgedAt;
        task.ReportNudgedSequence = row.ReportNudgedSequence;
        await isolated.SaveChangesAsync(ct);
    }

    public AgentTaskEvent AddedTerminalEvent(Guid taskId) =>
        db.ChangeTracker.Entries<AgentTaskEvent>()
            .Where(e => e.State == EntityState.Added && e.Entity.AgentTaskId == taskId)
            .Select(e => e.Entity)
            .First(e => e.Type is AgentTaskEventType.Completed or AgentTaskEventType.Failed or AgentTaskEventType.Blocked);

    public bool HasLocalSyncDebt(Guid taskId, int attempt) =>
        db.AgentTaskSyncDebts.Local.Any(d => d.TaskId == taskId && d.Attempt == attempt);

    public bool HasTrackedCommittedEvent(Guid taskId) =>
        db.ChangeTracker.Entries<AgentTaskEvent>().Any(e =>
            e.Entity.AgentTaskId == taskId && e.Entity.Type == AgentTaskEventType.Committed);

    public IReadOnlyList<StageOutcome> LocalStageOutcomes() => db.StageOutcomes.Local.ToList();

    public Task<long?> MaxTurnEndSequenceAtMostAsync(Guid sessionId, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId && t.Sequence <= sequence
            && t.Kind == TranscriptKinds.TurnEnd).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<AgentTask?> FindOpenTaskForSessionTrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<AgentTask?> FindOpenTaskByAttemptTrackedAsync(Guid taskId, int attempt, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId && t.Attempt == attempt && t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<AgentTask?> FindTaskForSessionTrackedAsync(Guid taskId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId && t.AgentSessionId == sessionId, ct);

    public Task<AgentTask?> FindTaskTrackedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask?> FindOpenTaskTrackedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<AgentTask?> FindTaskUntrackedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask> FindTaskUntrackedSingleAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);

    public Task<AgentTask?> FindTaskUntrackedSingleOrDefaultAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask?> FindBlockedWorktreeTaskTrackedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId
            && t.Status == AgentTaskStatus.Blocked && t.Workspace == WorkspaceMode.Worktree, ct);

    public Task<List<AgentTask>> ListFamilyUntrackedAsync(Guid rootTaskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.RootTaskId == rootTaskId).ToListAsync(ct);

    public Task<bool> SessionMatchesGenerationAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.StartedAt == generation, ct);

    public Task<bool> SessionIsStartingOrRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId
            && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running), ct);

    public async Task<bool> SessionIsLiveAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Status, s.EndedAt })
            .FirstOrDefaultAsync(ct);
        if (session is null || session.EndedAt is not null)
            return false;
        return session.Status is SessionStatus.Created or SessionStatus.Starting or SessionStatus.Running;
    }

    public Task<AgentSession> FindSessionUntrackedSingleAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindSessionUntrackedSingleOrDefaultAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindSessionUntrackedFirstAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<DateTime> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.StartedAt).SingleAsync(ct);

    public async Task<List<ReplyIncidentStamp>> ListUncorrelatedStampsAsync(Guid sessionId, CancellationToken ct)
    {
        var rows = await db.AgentIncidents
            .Where(i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.DelegateReportUncorrelated)
            .Select(i => new { i.SessionId, i.CreatedAt })
            .ToListAsync(ct);
        return rows.Select(i => new ReplyIncidentStamp(i.SessionId, i.CreatedAt)).ToList();
    }

    public Task<bool> IncidentKindExistsAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId && i.Kind == kind, ct);

    public Task<ApiErrorRecovery?> LatestQuotaBlockedRecoveryAsync(Guid? sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId && r.ResolvedReason == ApiErrorRecoveryReasons.QuotaBlocked)
            .OrderByDescending(r => r.StubSequence)
            .FirstOrDefaultAsync(ct);

    public Task<ApiErrorRecovery?> FindRecoveryTrackedAsync(Guid recoveryId, CancellationToken ct) =>
        db.ApiErrorRecoveries.FirstOrDefaultAsync(r => r.Id == recoveryId, ct);

    public Task<ModelAvailabilityHold?> FindHoldUntrackedAsync(Guid holdId, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking().FirstOrDefaultAsync(h => h.Id == holdId, ct);

    public Task<CapacityRecoveryWait?> FindCapacityWaitUntrackedAsync(Guid waitId, CancellationToken ct) =>
        db.CapacityRecoveryWaits.AsNoTracking().FirstOrDefaultAsync(w => w.Id == waitId, ct);

    public Task<int> CountBlockRoundsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().CountAsync(
            e => e.AgentTaskId == taskId
                && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Conflicted), ct);

    public Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence, ct);

    public Task<int> CountTranscriptEntriesAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.CountAsync(t => t.AgentSessionId == sessionId, ct);

    public Task<List<AgentTaskEventDto>> ListEventDtosAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId)
            .OrderBy(e => e.At).ThenBy(e => e.Id)
            .Select(e => new AgentTaskEventDto(e.Type, e.ModelLevel, e.Detail, e.At,
                e.LandingOperationId, e.LandingPublication, e.LandingCleanup, e.LandingMode) { EventId = e.Id })
            .ToListAsync(ct);

    public async Task<ReplyLiveQuestion?> FindLiveQuestionAsync(Guid sessionId, CancellationToken ct)
    {
        var entries = db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId);
        var lastBoundary = await entries
            .Where(t => t.Kind == TranscriptKinds.TurnEnd
                || t.Kind == TranscriptKinds.SessionRestartBoundary
                || (t.Kind == TranscriptKinds.CompactBoundary
                    && t.Text != null
                    && t.Text.Contains(TranscriptKinds.ManualCompactMarker))
                || (t.Kind == TranscriptKinds.UserPrompt
                    && t.Text != null
                    && t.Text.StartsWith(TranscriptKinds.InterruptedPromptPrefix)))
            .MaxAsync(t => (long?)t.Sequence, ct) ?? 0;

        var calls = await entries
            .Where(t => t.Kind == TranscriptKinds.ToolCall && t.Sequence > lastBoundary)
            .OrderByDescending(t => t.Sequence)
            .Select(t => new { t.Sequence, t.ToolName, t.ToolUseId })
            .ToListAsync(ct);
        var question = calls.FirstOrDefault(c => GrokQuestionTool.IsQuestionToolName(c.ToolName));
        if (question is null)
            return null;
        if (string.IsNullOrEmpty(question.ToolUseId))
            return new ReplyLiveQuestion(question.Sequence, "");

        var closed = await entries.AnyAsync(t => t.Kind == TranscriptKinds.ToolResult
            && t.ToolUseId == question.ToolUseId
            && t.Sequence > question.Sequence, ct);
        return closed ? null : new ReplyLiveQuestion(question.Sequence, question.ToolUseId);
    }

    public Task<SessionQueuedMessage?> FindQueuedByConversationKeyAsync(string conversationKey, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().FirstOrDefaultAsync(m => m.ConversationKey == conversationKey, ct);

    public async Task<List<DateTime>> ListUnreadRefinementTimesAsync(Guid taskId, Guid sessionId, CancellationToken ct)
    {
        // Interrupt refinements carry their own key; ordinary ones share task-input: with replies,
        // so those count only when their event is a Refined one.
        var interrupt = MidTurnInterruptPolicy.ConversationKeyPrefix + taskId.ToString("N") + ":";
        var input = "task-input:" + taskId.ToString("D") + ":";
        var rows = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending
                && m.ConversationKey != null
                && (m.ConversationKey.StartsWith(interrupt) || m.ConversationKey.StartsWith(input)))
            .OrderBy(m => m.CreatedAt)
            .Select(m => new { m.ConversationKey, m.CreatedAt })
            .ToListAsync(ct);
        if (rows.Count == 0) return [];
        var refined = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Refined)
            .Select(e => e.Id).ToListAsync(ct);
        return rows.Where(r => r.ConversationKey!.StartsWith(interrupt, StringComparison.Ordinal)
                || AgentTaskInputService.TryParseConversationKey(r.ConversationKey, out _, out var eventId) && refined.Contains(eventId))
            .Select(r => r.CreatedAt).ToList();
    }

    public Task<List<string>> ListRefinedDetailsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Refined)
            .Select(e => e.Detail)
            .ToListAsync(ct);

    public Task<bool> HasWarningContainingAsync(Guid taskId, string needle, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Warning && e.Detail.Contains(needle), ct);

    public Task<int> CountPriorCyberPolicyKillsAsync(Guid taskId, long stubSequence, string tag, CancellationToken ct)
    {
        var seqNeedle = $"(seq {stubSequence})";
        return db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.ApiErrorDeferred
            && e.Detail.Contains(tag)
            && !e.Detail.Contains(seqNeedle), ct);
    }

    public Task<bool> HasApiErrorDeferredSequenceAsync(Guid taskId, string seqNeedle, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.ApiErrorDeferred && e.Detail.Contains(seqNeedle), ct);

    public Task<bool> AgentHasChannelAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == agentId, ct);

    public Task<bool> LandRequestRecoversAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AnyAsync(r => r.Id == requestId && r.RecoveryMode != LandRecoveryMode.None, ct);

    public Task<AgentTaskLandRequest?> FindLandRequestTrackedAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.SingleOrDefaultAsync(r => r.Id == requestId, ct);

    public Task<Agent?> FindAgentTrackedAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public async Task<ReplyPersistedTask?> ReadPersistedTaskAsync(Guid taskId, CancellationToken ct)
    {
        var stored = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id == taskId)
            .Select(t => new { t.Status, t.CompletedAt, t.Attempt, t.AgentSessionId })
            .FirstOrDefaultAsync(ct);
        return stored is null ? null : new ReplyPersistedTask(stored.Status, stored.CompletedAt, stored.Attempt, stored.AgentSessionId);
    }

    public Task<bool> CompletionNotificationExistsAsync(Guid id, Guid sourceEventId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().AnyAsync(
            n => n.Id == id && n.SourceEventId == sourceEventId && n.Kind == LandNotificationKind.TaskCompletion, ct);

    public Task<Guid> LatestCompletionNotificationIdAsync(Guid taskId, string digest, Guid? preferredId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == taskId && n.Kind == LandNotificationKind.TaskCompletion && n.ContentDigest == digest)
            .OrderByDescending(n => n.Id == preferredId)
            .ThenByDescending(n => n.CreatedAt)
            .Select(n => n.Id).FirstAsync(ct);

    public Task<Guid?> ReadNotificationQueueMessageIdAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.Id == notificationId).Select(n => n.QueueMessageId).SingleOrDefaultAsync(ct);

    public async Task<List<ReplyRunningScopeRow>> ListRunningScopeCandidatesAsync(Guid exceptTaskId, CancellationToken ct)
    {
        var running = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id != exceptTaskId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && t.Scope != null
                && t.Workspace != WorkspaceMode.ReadOnly)
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new { t.Id, t.WorkingDirectory, t.RepoPath, t.Scope })
            .ToListAsync(ct);
        return running.Select(t => new ReplyRunningScopeRow(t.Id, t.WorkingDirectory, t.RepoPath, t.Scope)).ToList();
    }

    public async Task<ReplyInterruptBoundary> FindInterruptBoundaryAsync(Guid sessionId, long? sequence, CancellationToken ct)
    {
        var interrupted = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence == sequence)
            .Select(t => new { t.Sequence, t.Uuid, t.StopReason })
            .FirstAsync(ct);
        return new ReplyInterruptBoundary(interrupted.Sequence, interrupted.Uuid, interrupted.StopReason);
    }

    public Task<TranscriptEntry> FindTurnEndTrackedAsync(Guid sessionId, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.FirstAsync(t => t.AgentSessionId == sessionId
            && t.Sequence == sequence && t.Kind == TranscriptKinds.TurnEnd, ct);

    public Task<List<string>> ListAsyncAgentLaunchIdsAsync(Guid sessionId, long promptSequence, long? cap, CancellationToken ct) =>
        (
            from call in db.TranscriptEntries
            where call.AgentSessionId == sessionId
                && call.Sequence > promptSequence
                && (cap == null || call.Sequence < cap)
                && call.Kind == TranscriptKinds.ToolCall
                && call.ToolName == TranscriptKinds.AgentToolName
                && call.ToolUseId != null
            join result in db.TranscriptEntries
                    .Where(r => r.AgentSessionId == sessionId && r.Kind == TranscriptKinds.ToolResult)
                on call.ToolUseId equals result.ToolUseId
            where result.Text != null && result.Text.Contains(TranscriptKinds.AsyncAgentLaunchMarker)
            select call.ToolUseId!)
            .Distinct()
            .ToListAsync(ct);

    public Task<DateTime?> MaxTranscriptCreatedAfterAsync(Guid sessionId, long promptSequence, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId && t.Sequence > promptSequence)
            .MaxAsync(t => (DateTime?)t.CreatedAt, ct);

    public async Task<List<ReplyTurnText>> LoadAssistantTextsAsync(Guid sessionId, long afterSequence, long? beforeSequence, CancellationToken ct)
    {
        var query = db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.AssistantText
            && t.Sequence > afterSequence);
        if (beforeSequence is long cap)
            query = query.Where(t => t.Sequence < cap);
        var rows = await query.OrderBy(t => t.Sequence)
            .Select(t => new { t.Text, t.ApiCallId, t.IsApiError })
            .ToListAsync(ct);
        return rows.Select(t => new ReplyTurnText(t.Text, t.ApiCallId, t.IsApiError)).ToList();
    }

    public Task<StageOutcome?> LatestActiveReviewAsync(Guid stageTaskId, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.StageTaskId == stageTaskId && o.Stage == OrchestrationStage.Review)
            .OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id)
            .FirstOrDefaultAsync(ct);

    public Task<StageOutcome?> LatestReviewOutcomeUntrackedAsync(Guid stageTaskId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking()
            .Where(o => o.StageTaskId == stageTaskId && o.Stage == OrchestrationStage.Review)
            .OrderByDescending(o => o.RecordedAt)
            .FirstOrDefaultAsync(ct);

    public Task<List<StageOutcome>> ListActiveOutcomesForTaskAsync(Guid stageTaskId, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.StageTaskId == stageTaskId)
            .ToListAsync(ct);

    public Task<List<StageOutcome>> ListStageOutcomesTrackedAsync(Guid stageTaskId, OrchestrationStage stage, CancellationToken ct) =>
        db.StageOutcomes.Where(o => o.StageTaskId == stageTaskId && o.Stage == stage).ToListAsync(ct);

    public Task<List<StageOutcome>> ListActiveStageOutcomesAsync(Guid stageTaskId, OrchestrationStage stage, CancellationToken ct) =>
        StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.StageTaskId == stageTaskId && o.Stage == stage)
            .ToListAsync(ct);

    public async Task<ReplyNudgeTimes?> ReadNudgeTimesAsync(Guid messageId, CancellationToken ct)
    {
        var row = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Id == messageId)
            .Select(m => new { m.CreatedAt, m.SentAt })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new ReplyNudgeTimes(row.CreatedAt, row.SentAt);
    }

    public async Task<ReplyQueueStatus?> ReadQueueStatusAsync(Guid messageId, CancellationToken ct)
    {
        var row = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Id == messageId)
            .Select(m => new { m.Status, m.SentAt })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new ReplyQueueStatus(row.Status, row.SentAt);
    }

    public Task<List<Guid>> ListPendingWaitNotesAsync(Guid parentSessionId, string waitKey, Guid taskId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == parentSessionId
                && m.ConversationKey == waitKey
                && m.SourceTaskId == taskId
                && m.Status == QueuedMessageStatus.Pending
                && m.DeliveryAttempts == 0)
            .Select(m => m.Id)
            .ToListAsync(ct);

    public async Task<List<string>> ListReportTokenTextsAsync(Guid sessionId, long? afterSequence, CancellationToken ct)
    {
        var tokenQuery = db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId
                && e.Kind == TranscriptKinds.AssistantText
                && e.Text != null
                && e.Text.Contains("[antiphon-report:"));
        if (afterSequence is long replyWatermark)
            tokenQuery = tokenQuery.Where(e => e.Sequence > replyWatermark);
        return await tokenQuery.Select(e => e.Text!).ToListAsync(ct);
    }

    public Task<List<AgentTaskEvent>> ListCommitRecoveryEventsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e =>
            e.AgentTaskId == taskId && (e.Type == AgentTaskEventType.Committed
                || e.Type == AgentTaskEventType.CommitRecoveryStarted
                || e.Type == AgentTaskEventType.CommitRecoveryNotNeeded
                || e.Type == AgentTaskEventType.CommitRecoveryAbandoned)).ToListAsync(ct);

    public Task<bool?> ReadProjectCommitOnSettleAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.CommitOnSettle).FirstOrDefaultAsync(ct);

    public Task<string?> ReadCardIdentifierAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId).Select(c => c.Identifier).FirstOrDefaultAsync(ct);

    public Task<List<AgentTaskPark>> ListUnreservedParksAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().Where(p => p.TaskId == taskId
            && p.Attempt == attempt && p.RunnerSeatReleaseId == null
            && (p.State == AgentTaskParkState.Requested || p.State == AgentTaskParkState.Published)).ToListAsync(ct);

    private static string FallbackCaller(string file, string member)
    {
        var name = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var source = DbCommandMetrics.TagSegment(name);
        var caller = DbCommandMetrics.TagSegment(member);
        return source[..Math.Min(source.Length, 20)] + "." + caller[..Math.Min(caller.Length, 20)];
    }
}
