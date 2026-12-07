using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CheckCompactionContinuationStore(AppDbContext db) : ICheckCompactionContinuationStore
{
    /// <summary>Equals <c>ApiErrorRecoveryService.WallUnparsedFailureReason</c>; a SQL literal in the capacity-hold read.</summary>
    internal const string WallUnparsedFailureReason = "WallUnparsed";

    public ITaskSupervisionNoticeWriterStore Notices { get; } = new TaskSupervisionNoticeWriterStore(db);

    public ILandCompletionFactsStore LandFacts { get; } = new LandCompletionFactsStore(db);

    public IStandingSessionOwnershipStore Ownership { get; } = new StandingSessionOwnershipStore(db);

    public Task<List<Guid>> ListSeatIdsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.StandingSpecialistRole == StandingSpecialistSeats.Role)
            .Select(a => a.Id)
            .ToListAsync(ct);

    public Task<List<Guid>> ListUnresolvedEpisodeIdsAsync(CancellationToken ct) =>
        db.CheckCompactionRecoveries.AsNoTracking()
            .Where(r => CheckCompactionRecoveryStates.Unresolved.Contains(r.State))
            .Select(r => r.Id)
            .ToListAsync(ct);

    public Task<CheckCompactionRecovery?> FindEpisodeTrackedAsync(Guid id, CancellationToken ct) =>
        db.CheckCompactionRecoveries.FirstOrDefaultAsync(r => r.Id == id, ct);

    public Task<CheckCompactionRecovery?> FindEpisodeTrackedAsync(Guid seatId, Guid sessionId, DateTime acceptedStartedAt,
        string boundaryIdentity, CancellationToken ct) =>
        db.CheckCompactionRecoveries.FirstOrDefaultAsync(r =>
            r.PhysicalAgentId == seatId
            && r.SessionId == sessionId
            && r.AcceptedStartedAt == acceptedStartedAt
            && r.BoundaryIdentity == boundaryIdentity, ct);

    public Task ReloadEpisodeAsync(CheckCompactionRecovery episode, CancellationToken ct) =>
        db.Entry(episode).ReloadAsync(ct);

    public void AddEpisode(CheckCompactionRecovery episode) => db.CheckCompactionRecoveries.Add(episode);

    public Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct) =>
        CheckCompactionAdmission.BlocksAutomaticRestartAsync(db, agentId, ct);

    public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking().FirstOrDefaultAsync(s => s.AgentId == agentId, ct);

    public Task<AgentSupervisionState?> FindSupervisionStateTrackedAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.FirstOrDefaultAsync(s => s.AgentId == agentId, ct);

    public void AddSupervisionState(AgentSupervisionState state) => db.AgentSupervisionStates.Add(state);

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentSession?> FindSessionTrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AsNoTracking().FirstOrDefaultAsync(r => r.AgentId == ownerId, ct);

    public async Task<List<CheckCompactionOpenTaskRow>> ListOpenSeatTasksAsync(Guid seatId, CancellationToken ct) =>
        (await db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == seatId
                && (t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked
                    || t.Status == AgentTaskStatus.Queued))
            .Select(t => new { t.Role, t.CardId })
            .ToListAsync(ct))
        .Select(t => new CheckCompactionOpenTaskRow(t.Role, t.CardId))
        .ToList();

    public async Task<List<CheckCompactionPendingRow>> ListPendingQueueFactsAsync(Guid sessionId, CancellationToken ct) =>
        (await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
            .Select(m => new { m.Origin, m.DeliveryAttempts, m.LastDeliveryStartedAt, m.LastDeliveryBaselineSequence, m.DeliveryVerdict, m.SentAt })
            .ToListAsync(ct))
        .Select(m => new CheckCompactionPendingRow(m.Origin, m.DeliveryAttempts, m.LastDeliveryStartedAt,
            m.LastDeliveryBaselineSequence, m.DeliveryVerdict, m.SentAt))
        .ToList();

    public Task<bool> HasCheckTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t =>
            t.AgentSessionId == sessionId && t.Role == StandingSpecialistSeats.Role, ct);

    public Task<List<Guid>> ListCheckTaskIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Role == StandingSpecialistSeats.Role)
            .Select(t => t.Id)
            .ToListAsync(ct);

    public Task<bool> HasModelHoldAsync(AgentKind kind, string alias, DateTime now, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking().AnyAsync(h =>
            h.Kind == kind
            && h.ClearedAt == null
            && (h.ModelAlias == alias || h.ModelAlias == ModelAlias.KindWide)
            && (h.DisabledUntil == null || h.DisabledUntil > now), ct);

    public Task<bool> HasProviderHoldAsync(AgentKind kind, DateTime now, CancellationToken ct) =>
        db.CapacityRecoveryProviderStates.AsNoTracking().AnyAsync(s =>
            s.Kind == kind && s.NextAdmissionAt != null && s.NextAdmissionAt > now, ct);

    public async Task<bool> HasTerminalCapacityHoldAsync(Guid sessionId, CancellationToken ct)
    {
        var lastPromptSeq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt)
            .MaxAsync(t => (long?)t.Sequence, ct) ?? 0;

        return await db.ApiErrorRecoveries
            .AnyAsync(r => r.AgentSessionId == sessionId
                && r.StubSequence > lastPromptSeq
                && r.ResolvedReason != null
                && (r.ResolvedReason == ApiErrorRecoveryReasons.WallModelPaused
                    || r.ResolvedReason == ApiErrorRecoveryReasons.WallParked
                    || r.ResolvedReason == ApiErrorRecoveryReasons.NeedsHuman
                    || r.ResolvedReason == ApiErrorRecoveryReasons.UnknownExhausted
                    || r.ResolvedReason == WallUnparsedFailureReason), ct);
    }

    public Task<bool> HasUnresolvedNeedsHumanAsync(Guid sessionId, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking().AnyAsync(r =>
            r.AgentSessionId == sessionId
            && r.ResolvedAt == null
            && r.Classification == ApiErrorClassification.NeedsHuman, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public Task<List<string>> ListHumanSentBodiesAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.SentAt != null
                && (m.Origin == QueuedMessageOrigin.Ui
                    || m.Origin == QueuedMessageOrigin.Channel
                    || m.Origin == QueuedMessageOrigin.Scheduled))
            .Select(m => m.Body)
            .ToListAsync(ct);

    public async Task<CheckCompactionTranscriptStamp> ReadTranscriptStampAsync(Guid sessionId, CancellationToken ct)
    {
        var query = db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId);
        var count = await query.CountAsync(ct);
        if (count == 0)
            return new CheckCompactionTranscriptStamp(0, -1, 0);
        var max = await query.MaxAsync(t => t.Sequence, ct);
        // length() only. A null check here becomes CASE WHEN "Text", which the load witness
        // counts as projecting the column. length(NULL) is NULL and SUM skips it.
        var chars = await query.SumAsync(t => (long?)t.Text!.Length, ct) ?? 0L;
        return new CheckCompactionTranscriptStamp(count, max, chars);
    }

    public async Task<List<CheckCompactionSlimRow>> ListSlimTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        (await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .OrderBy(t => t.Sequence)
            .Select(t => new { t.Sequence, t.Kind, t.Timestamp, t.CreatedAt, t.Uuid, t.ToolUseId })
            .ToListAsync(ct))
        .Select(t => new CheckCompactionSlimRow(t.Sequence, t.Kind, t.Timestamp, t.CreatedAt, t.Uuid, t.ToolUseId))
        .ToList();

    public async Task<List<CheckCompactionTextRow>> ListCompactBoundaryTextsAsync(Guid sessionId, CancellationToken ct) =>
        (await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.CompactBoundary)
            .Select(t => new { t.Sequence, t.Text })
            .ToListAsync(ct))
        .Select(t => new CheckCompactionTextRow(t.Sequence, t.Text))
        .ToList();

    public async Task<List<CheckCompactionTextRow>> ListInterruptPromptTextsAsync(Guid sessionId, string interruptPrefix,
        CancellationToken ct) =>
        (await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null
                && t.Text.Contains(interruptPrefix))
            .Select(t => new { t.Sequence, t.Text })
            .ToListAsync(ct))
        .Select(t => new CheckCompactionTextRow(t.Sequence, t.Text))
        .ToList();

    public async Task<List<CheckCompactionTextRow>> ListUserPromptTextsAsync(Guid sessionId, long? afterSequence,
        CancellationToken ct)
    {
        var prompts = afterSequence is not long start
            ? db.TranscriptEntries.AsNoTracking().Where(t =>
                t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt)
            : db.TranscriptEntries.AsNoTracking().Where(t =>
                t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Sequence > start);
        return (await prompts.Select(t => new { t.Sequence, t.Text }).ToListAsync(ct))
            .Select(t => new CheckCompactionTextRow(t.Sequence, t.Text))
            .ToList();
    }

    public Task<AgentTask?> FindLatestUsefulCheckAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Role == StandingSpecialistSeats.Role
                && t.Status == AgentTaskStatus.Succeeded
                && t.Result != null
                && t.Result != ""
                && t.CreatedAt >= since)
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<TranscriptEntry?> FindLatestPromptWithMarkerAsync(Guid sessionId, string marker, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null
                && t.Text.Contains(marker))
            .OrderByDescending(t => t.Sequence)
            .FirstOrDefaultAsync(ct);

    public Task<bool> HasTurnEndAfterAsync(Guid sessionId, long sequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(t =>
            t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.TurnEnd
            && t.Sequence > sequence, ct);

    public async Task<CheckCompactionCorrelatedRequest?> FindWinningCheckRequestAsync(Guid checkTaskId, CancellationToken ct)
    {
        var correlated = await (
            from attempt in db.SpecialistAttempts.AsNoTracking()
            join request in db.SpecialistRequests.AsNoTracking() on attempt.RequestId equals request.Id
            where attempt.TaskId == checkTaskId
                && request.WinnerAttemptId == attempt.Id
                && request.Purpose == SpecialistRequestPurpose.Check
                && request.CheckedTaskId != null
                && request.CallerMessageId != null
            select new { Attempt = attempt, Request = request })
            .FirstOrDefaultAsync(ct);
        return correlated is null ? null : new CheckCompactionCorrelatedRequest(correlated.Attempt, correlated.Request);
    }

    public Task<SessionQueuedMessage?> FindCallerNoteAsync(Guid? messageId, Guid parentSessionId, Guid subjectTaskId,
        CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == messageId
                && m.AgentSessionId == parentSessionId
                && m.Origin == QueuedMessageOrigin.Check
                && m.SourceTaskId == subjectTaskId
                && m.Status == QueuedMessageStatus.Sent
                && m.Body != "", ct);

    public Task<List<TranscriptEntry>> ListUserPromptsAfterAsync(Guid sessionId, long floor, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null
                && t.Sequence > floor)
            .OrderBy(t => t.Sequence)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListSeatOccupantsTrackedAsync(Guid seatId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.AgentId == seatId
                && t.AgentSessionId == sessionId
                && t.Role == StandingSpecialistSeats.Role
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListMessagesContainingTrackedAsync(Guid sessionId, string token,
        CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId
                && m.Body.Contains(token))
            .ToListAsync(ct);

    public Task<List<Guid>> ListRetiredBriefTaskIdsAsync(Guid seatId, Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentId == seatId
                && t.AgentSessionId == sessionId
                && t.Role == StandingSpecialistSeats.Role
                && t.Status == AgentTaskStatus.Failed
                && (t.FailureCode == AgentTaskFailureCode.CompactionRecoveryRetiredGeneration
                    || t.FailureCode == AgentTaskFailureCode.CompactionContinuationStalled))
            .Select(t => t.Id)
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListPendingMessagesContainingTrackedAsync(Guid sessionId, string token,
        CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && m.Body.Contains(token))
            .ToListAsync(ct);

    public Task<List<LegacyCheckNotePublication>> ListLegacyPublicationsAsync(Guid seatId, Guid interpreterSessionId,
        Guid interpretationTaskId, CancellationToken ct) =>
        db.LegacyCheckNotePublications.AsNoTracking()
            .Where(p => p.PhysicalAgentId == seatId
                && p.InterpreterSessionId == interpreterSessionId
                && p.InterpretationTaskId == interpretationTaskId)
            .ToListAsync(ct);

    public Task<SessionQueuedMessage?> FindLatestQueuedForNotificationAsync(Guid notificationId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.SourceLandNotificationId == notificationId)
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefaultAsync(ct);

    public Task<AgentTaskLandNotification?> FindLandNotificationTrackedAsync(Guid notificationId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.FirstOrDefaultAsync(n => n.Id == notificationId, ct);

    public void AddTaskEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddLandNotification(AgentTaskLandNotification notification) => db.AgentTaskLandNotifications.Add(notification);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
