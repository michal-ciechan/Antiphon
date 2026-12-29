using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: the queries <c>AttentionService</c>'s partials ran on its context, moved unchanged. Each method's
/// parameter keeps the name of the local the partial captured, so the SQL parameter names are the same too.
/// </summary>
public sealed partial class AttentionStore(AppDbContext db) : IAttentionStore
{
    public IFailedTaskSessionOwnershipStore FailedOwnership { get; } = new FailedTaskSessionOwnershipStore(db);

    public Task<List<AmbiguousSlotRelease>> ListAmbiguousSlotReleasesAsync(CancellationToken ct) =>
        new WorkspaceSlotReleaseStore(db).ListAmbiguousAsync(ct);

    public Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(
        IReadOnlyCollection<Guid> sessionIds, string caller, CancellationToken ct) =>
        TranscriptWorkingStateQuery.ReadAsync(db, sessionIds, ct, caller);

    public Task<List<ChannelOutboundDelivery>> ListOpenOutboundDeliveriesAsync(CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking()
            .Include(d => d.Channel)
            .Where(d => d.State == ChannelOutboundDeliveryState.Held
                || d.State == ChannelOutboundDeliveryState.Failed
                || d.State == ChannelOutboundDeliveryState.PublishUncertain)
            .OrderBy(d => d.CreatedAt).Take(100).ToListAsync(ct);

    // Told confirms this late report. A receipt on the task can be for the original failure
    // before the late report existed, and a superseded notice may never have reached anyone.
    // CARD-2871: any other notice shows only while its typed pointer proves nothing; no sweep can settle it.
    public Task<List<TaskSupervisionNotice>> ListOpenSupervisionNoticesAsync(CancellationToken ct) =>
        (from n in db.TaskSupervisionNotices.AsNoTracking()
         where n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent
                 && (n.State == TaskSupervisionNoticeState.Pending || n.State == TaskSupervisionNoticeState.Superseded)
             || n.State == TaskSupervisionNoticeState.Pending
                 && n.ReasonCode == TaskSupervisionNotice.PointerContentMismatch
         join task in db.AgentTasks on n.TaskId equals task.Id into tasks
         from t in tasks.DefaultIfEmpty()
         // Retry reuses the row. The notice was created while the failed attempt was current.
         where t == null || !(t.Attempt > n.Attempt && t.Status == AgentTaskStatus.Succeeded && t.CompletedAt > n.CreatedAt)
         join source in db.AgentTaskEvents on n.SourceEventId equals source.Id into events
         from failure in events.DefaultIfEmpty()
         let failedAt = t.Attempt == n.Attempt ? t.CompletedAt : (DateTime?)failure.At
         // A follow-up that only examined the failed work, such as a Review or an Investigate, replaces nothing.
         where t == null || t.CardId == null || !db.AgentTasks.Any(later => later.CardId == t.CardId
             && (later.Role == t.Role || later.Role == AgentTaskRole.Code || later.Role == AgentTaskRole.Debug)
             && later.CreatedAt > failedAt && later.CompletedAt > failedAt && later.Status == AgentTaskStatus.Succeeded
             && (later.FollowUpOfTaskId == t.Id || later.RepairSourceTaskId == t.Id
                 || (!string.IsNullOrWhiteSpace(t.WorktreeBranch) && later.WorktreeBranch == t.WorktreeBranch)))
         orderby n.CreatedAt, n.Id
         select n).ToListAsync(ct);

    public Task<Dictionary<Guid, AgentTaskPark>> LoadSeatReleaseParksAsync(CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking()
            .Where(p => p.RunnerSeatReleaseId != null && p.SyncState != AgentTaskParkSyncState.NotRequired)
            .ToDictionaryAsync(p => p.RunnerSeatReleaseId!.Value, ct);

    public Task<List<RunnerSeatRelease>> ListSeatReleasesAsync(DateTime candidatesSince, Guid[] syncDebt, CancellationToken ct) =>
        db.RunnerSeatReleases.AsNoTracking()
            .Where(r => r.State != RunnerSeatReleaseState.Confirmed || r.ConfirmedAt == null
                || r.ConfirmedAt >= candidatesSince || syncDebt.Contains(r.Id)).ToListAsync(ct);

    public Task<Dictionary<Guid, AttentionReleaseTaskRow>> LoadReleaseTasksAsync(Guid[] taskIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id))
            .Select(t => new AttentionReleaseTaskRow(t.Id, t.CardId, t.Attempt, t.Status)).ToDictionaryAsync(t => t.Id, ct);

    public Task<Dictionary<Guid, AttentionCardBoardRow>> LoadCardBoardsAsync(Guid[] cardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => cardIds.Contains(c.Id))
            .Select(c => new AttentionCardBoardRow(c.Id, c.BoardId)).ToDictionaryAsync(c => c.Id, ct);

    public Task<List<Agent>> ListUnreleasedPoolDelegatesAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.IsPoolDelegate && !a.AlwaysOn && a.BoardId == null
                && a.StandingSpecialistRole == null && a.StandingSpecialistOwnerId == null
                && a.Status != AgentStatus.Stopped && a.PoolIdleSince == null
                && a.PersistentSessionId != null)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AgentSession>> LoadLivePoolSessionsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id) && s.EndedAt == null
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping))
            .ToDictionaryAsync(s => s.Id, ct);

    public Task<List<AttentionPoolTaskRow>> ListPoolAgentTasksAsync(List<Guid> agentIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId != null && agentIds.Contains(t.AgentId.Value))
            .Select(t => new AttentionPoolTaskRow(t.Id, t.AgentId, t.Status, t.CompletedAt, t.SourceLandingOperationId))
            .ToListAsync(ct);

    public Task<List<AgentSession>> ListUnownedSessionCandidatesAsync(DateTime cutoff, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.CardId == null && s.EndedAt == null
                && s.StartedAt < cutoff
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping)
                && !db.AgentTasks.Any(t => t.AgentSessionId == s.Id
                    && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked)))
            .ToListAsync(ct);

    public Task<List<string?>> ListSessionPointersAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.PersistentSessionId != null)
            .Select(a => a.PersistentSessionId).ToListAsync(ct);

    public Task<List<AttentionSessionPointerRow>> ListSessionPointerOwnersAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.PersistentSessionId != null)
            .Select(a => new AttentionSessionPointerRow(a.Id, a.PersistentSessionId)).ToListAsync(ct);

    public Task<Dictionary<Guid, AttentionPendingReleaseDebt>> LoadPendingReleaseDebtAsync(DateTime cutoff, CancellationToken ct) =>
        RunnerSlotStore.PendingIntents(db)
            .Where(i => i.SessionId != null && i.CreatedAt < cutoff)
            .GroupBy(i => i.SessionId!.Value)
            .Select(g => new AttentionPendingReleaseDebt(
                g.Key,
                g.Count(),
                g.Count(i => i.FailureReason!.StartsWith(RunnerSlotIntentMarkers.KillGeneration)),
                g.OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).First()))
            .ToDictionaryAsync(g => g.SessionId, ct);

    public Task<Dictionary<Guid, AgentSession>> LoadStopStuckSessionsAsync(DateTime cutoff, List<Guid> pendingIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => (s.Status == SessionStatus.Stopping && s.LastSeenAt < cutoff) || pendingIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

    public Task<Dictionary<Guid, string>> LoadSessionKindsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.AgentKind.ToString(), ct);

    public Task<List<Guid>> ListFailedTaskHeldSessionIdsAsync(SessionStatus[] held, CancellationToken ct) =>
        (from task in db.AgentTasks.AsNoTracking()
            join session in db.AgentSessions.AsNoTracking() on task.AgentSessionId equals session.Id
            where task.Status == AgentTaskStatus.Failed
                && task.AgentSessionId != null
                && held.Contains(session.Status)
                && session.StartedAt != default
            select session.Id).Distinct().ToListAsync(ct);

    public Task<Dictionary<Guid, AgentSession>> LoadSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => sessionIds.Contains(session.Id))
            .ToDictionaryAsync(session => session.Id, ct);

    public Task<Dictionary<Guid, AgentTask>> LoadTasksAsync(List<Guid> ownerIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(task => ownerIds.Contains(task.Id))
            .ToDictionaryAsync(task => task.Id, ct);

    public Task<List<TaskSupervisionNotice>> ListFailureDelegateNoticesAsync(List<Guid> ownerIds, CancellationToken ct) =>
        db.TaskSupervisionNotices.AsNoTracking().Where(n => ownerIds.Contains(n.TaskId)
            && n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate).ToListAsync(ct);

    public Task<List<AgentIncident>> ListPoolHoldIncidentsAsync(CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId != null && (i.Kind == AgentIncidentKind.PooledSessionWorkingPastTtl
                || i.Kind == AgentIncidentKind.DelegateReleaseUnresolved
                    && i.FailureReason == IAgentTaskDispatcherStore.UnpublishedSeat))
            .ToListAsync(ct);

    public Task<List<Guid>> ListSessionsWithOpenTasksAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(task => task.AgentSessionId != null
                && sessionIds.Contains(task.AgentSessionId.Value)
                && (task.Status == AgentTaskStatus.Queued
                    || task.Status == AgentTaskStatus.Dispatched
                    || task.Status == AgentTaskStatus.Working
                    || task.Status == AgentTaskStatus.Blocked))
            .Select(task => task.AgentSessionId!.Value)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AttentionTaskInputEventRow>> LoadTaskInputEventsAsync(Guid[] taskIds, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => taskIds.Contains(e.AgentTaskId) && e.InputBody != null
                && (e.Type == AgentTaskEventType.Refined || e.Type == AgentTaskEventType.Replied))
            .Select(e => new AttentionTaskInputEventRow(e.Id, e.AgentTaskId, e.AgentSessionId, e.Type))
            .ToDictionaryAsync(e => e.Id, ct);

    public Task<List<AttentionTaskInputQueueRow>> ListTaskInputQueueRowsAsync(
        Guid[] sessionIds, string[] inputKeys, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => sessionIds.Contains(m.AgentSessionId)
                && m.Origin == QueuedMessageOrigin.Delegation
                && ((m.ConversationKey != null && inputKeys.Contains(m.ConversationKey))
                    || (m.ConversationKey == null && m.Body.Contains("REFINEMENT")
                        && m.Body.Contains(".md"))))
            .OrderBy(m => m.Sequence)
            .Select(m => new AttentionTaskInputQueueRow(m.Id, m.AgentSessionId, m.Sequence, m.Body,
                m.ConversationKey, m.RemoteSpillRelativePath)).ToListAsync(ct);

    public Task<List<AttentionTranscriptRow>> ListStrongInputWindowAsync(Guid sessionId, string[] patterns, CancellationToken ct)
    {
        // FirstOrDefault stays inside the range expression: PostgreSQL evaluates one
        // scalar LIMIT 1 floor, with no separate candidate reader to drain on dispose.
        var candidateFloor = db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null && patterns.Any(pattern => EF.Functions.Like(t.Text, pattern, "!")))
            .OrderBy(t => t.Sequence)
            .Select(t => (long?)t.Sequence);
        return db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence >= candidateFloor.FirstOrDefault()
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.AssistantText))
            .OrderBy(t => t.Sequence)
            .Select(t => new AttentionTranscriptRow(t.Sequence, t.Kind, t.Text, t.Timestamp ?? t.CreatedAt))
            .ToListAsync(ct);
    }

    public Task<List<AttentionDelegationBodyRow>> ListDelegationBodiesAsync(Guid[] relevantSessionIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => relevantSessionIds.Contains(m.AgentSessionId)
                && m.Origin == QueuedMessageOrigin.Delegation)
            .Select(m => new AttentionDelegationBodyRow(m.AgentSessionId, m.Body)).ToListAsync(ct);

    public Task<List<AttentionPromptHeaderRow>> ListWeakArmPromptsAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt && t.Text != null)
            .OrderBy(t => t.Sequence)
            .Select(t => new AttentionPromptHeaderRow(t.Sequence, t.Kind, t.Timestamp ?? t.CreatedAt))
            .Take(IAttentionStore.WeakArmPromptProbeRows)
            .ToListAsync(ct);

    public Task<List<AttentionTranscriptRow>> ListWeakArmAssistantsAsync(
        Guid sessionId, AttentionTranscriptRow receipt, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.AssistantText
                && t.Sequence > receipt.Sequence)
            .OrderBy(t => t.Sequence)
            .Select(t => new AttentionTranscriptRow(t.Sequence, t.Kind, t.Text, t.Timestamp ?? t.CreatedAt))
            .Take(IAttentionStore.WeakArmAssistantRowBound)
            .ToListAsync(ct);

    public Task<List<AttentionTranscriptRow>> ListWeakArmPhraseRowsAsync(
        Guid sessionId, long after, IReadOnlyList<string> phrases, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.AssistantText
                && t.Sequence > after && t.Text != null
                && phrases.Any(phrase => EF.Functions.ILike(t.Text, "%" + phrase + "%")))
            .OrderBy(t => t.Sequence)
            .Select(t => new AttentionTranscriptRow(t.Sequence, t.Kind, t.Text, t.Timestamp ?? t.CreatedAt))
            .Take(IAttentionStore.WeakArmPhraseProbeRows)
            .ToListAsync(ct);

    public Task<List<AttentionTranscriptRow>> ListWeakArmFullWindowAsync(
        Guid sessionId, AttentionTranscriptRow receipt, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence >= receipt.Sequence
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.AssistantText))
            .OrderBy(t => t.Sequence)
            .Select(t => new AttentionTranscriptRow(t.Sequence, t.Kind, t.Text, t.Timestamp ?? t.CreatedAt))
            .ToListAsync(ct);
}
