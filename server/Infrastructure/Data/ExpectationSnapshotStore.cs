using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ExpectationSnapshotStore(AppDbContext db) : IExpectationSnapshotStore
{
    private static readonly AgentTaskStatus[] OpenStatuses =
    [
        AgentTaskStatus.Queued,
        AgentTaskStatus.Dispatched,
        AgentTaskStatus.Working,
        AgentTaskStatus.Blocked,
    ];

    private static readonly SessionStatus[] LiveSessions =
    [
        SessionStatus.Starting,
        SessionStatus.Running,
        SessionStatus.Stopping,
    ];

    public ITaskProgressStore Progress { get; } = new TaskProgressStore(db);

    public async Task<ExpectationBoardRow?> FindBoardAsync(Guid boardId, CancellationToken ct)
    {
        var board = await db.Boards.AsNoTracking()
            .Where(row => row.Id == boardId)
            .Select(row => new { row.Id, row.ProjectId, row.ArchivedAt })
            .SingleOrDefaultAsync(ct);
        return board is null ? null : new ExpectationBoardRow(board.Id, board.ProjectId, board.ArchivedAt);
    }

    public async Task<List<ExpectationCardBindingRow>> ListCardBindingsAsync(Guid boardId, Guid projectId, CancellationToken ct) =>
        (await db.Cards.AsNoTracking()
            .Where(card => card.BoardId == boardId || card.Board.ProjectId == projectId)
            .Select(card => new { card.Id, card.BoardId, ProjectId = card.Board.ProjectId })
            .ToListAsync(ct))
        .Select(card => new ExpectationCardBindingRow(card.Id, card.BoardId, card.ProjectId)).ToList();

    public Task<List<ExpectationTaskRow>> ListScopedTasksAsync(List<Guid> cardIds, Guid projectId, DateTime windowStart,
        DateTime asOf, CancellationToken ct)
    {
        var taskQuery = db.AgentTasks.AsNoTracking().Where(task =>
            OpenStatuses.Contains(task.Status)
            || (task.DispatchedAt != null && task.DispatchedAt > windowStart && task.DispatchedAt <= asOf));
        taskQuery = cardIds.Count == 0
            ? taskQuery.Where(task => task.CardId == null && task.ProjectId == projectId)
            : taskQuery.Where(task =>
                (task.CardId != null && cardIds.Contains(task.CardId.Value))
                || (task.CardId == null && task.ProjectId == projectId));

        return taskQuery
            .Select(task => new ExpectationTaskRow(
                task.Id,
                task.CardId,
                task.ProjectId,
                task.ParentSessionId,
                task.Status,
                task.Role,
                task.RunnerId,
                task.RepoPath,
                task.CreatedAt,
                task.AgentSessionId,
                task.DispatchedAt,
                task.Result != null || task.ResultFilePath != null,
                task.RemoteWorktreePath != null))
            .ToListAsync(ct);
    }

    public Task<Dictionary<Guid, Guid?>> MapStandingAgentsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => sessionIds.Contains(session.Id))
            .Select(session => new { session.Id, session.StandingAgentId })
            .ToDictionaryAsync(session => session.Id, session => session.StandingAgentId, ct);

    public Task<List<ExpectationEventRow>> ListStintEventsAsync(List<Guid> taskIds, DateTime asOf, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(row => taskIds.Contains(row.AgentTaskId)
                && row.At <= asOf
                && (row.Type == AgentTaskEventType.Dispatched
                    || row.Type == AgentTaskEventType.Retried
                    || row.Type == AgentTaskEventType.Escalated
                    || row.Type == AgentTaskEventType.Rerouted
                    || row.Type == AgentTaskEventType.Held
                    || row.Type == AgentTaskEventType.HeldAged))
            .Select(row => new ExpectationEventRow(row.Id, row.AgentTaskId, row.Type, row.At, row.Detail))
            .ToListAsync(ct);

    public Task<ExpectationWatchState?> FindWatchStateAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationWatchStates.AsNoTracking()
            .SingleOrDefaultAsync(row => row.DirectiveId == directiveId, ct);

    public Task<List<ExpectationOpenEpisodeRow>> ListOpenEpisodesAsync(string directiveId, string configDigest,
        CancellationToken ct) =>
        db.ExpectationEpisodes.AsNoTracking()
            .Where(row => row.DirectiveId == directiveId && row.ResolvedAt == null && row.ConfigDigest == configDigest)
            .Select(row => new ExpectationOpenEpisodeRow(row.Kind, row.SubjectKey, row.FirstObservedAt, row.Evidence))
            .ToListAsync(ct);

    public Task<List<Card>> ListBacklogCardsAsync(Guid boardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Include(card => card.ExternalIssueRef)
            .Where(card => card.BoardId == boardId
                && card.Status == CardStatus.Backlog
                && card.ArchivedAt == null)
            // A card with an open BlockedBy row is not eligible backlog (CARD-0100).
            .Where(CardBlockers.NotBlocked)
            .ToListAsync(ct);

    public Task<List<Guid>> ListLiveSessionCardIdsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => session.CardId != null
                && cardIds.Contains(session.CardId.Value)
                && LiveSessions.Contains(session.Status))
            .Select(session => session.CardId!.Value)
            .ToListAsync(ct);

    public Task<List<Guid>> ListOpenTaskCardIdsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(task => task.CardId != null
                && cardIds.Contains(task.CardId.Value)
                && OpenStatuses.Contains(task.Status))
            .Select(task => task.CardId!.Value)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, SessionStatus>> MapSessionStatusesAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => sessionIds.Contains(session.Id))
            .ToDictionaryAsync(session => session.Id, session => session.Status, ct);

    public Task<Dictionary<Guid, DateTime>> MapLastTaskActivityAsync(List<Guid> taskIds, DateTime asOf, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(row => taskIds.Contains(row.AgentTaskId)
                && row.Type != AgentTaskEventType.Check
                && row.At <= asOf)
            .GroupBy(row => row.AgentTaskId)
            .Select(group => new { TaskId = group.Key, At = group.Max(row => row.At) })
            .ToDictionaryAsync(row => row.TaskId, row => row.At, ct);

    public Task<Dictionary<Guid, DateTime>> MapLastTranscriptActivityAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(row => sessionIds.Contains(row.AgentSessionId)
                && !((row.Kind == TranscriptKinds.UserPrompt
                        || row.Kind == TranscriptKinds.QueuedUserPrompt)
                    && row.Text != null && row.Text.StartsWith("[expectation-nudge:"))
                && !(row.Kind == TranscriptKinds.AssistantText
                    && row.Text != null && row.Text.Contains("[expectation-ack:")))
            .GroupBy(row => row.AgentSessionId)
            .Select(group => new
            {
                SessionId = group.Key,
                At = group.Max(row => row.Timestamp ?? row.CreatedAt),
            })
            .ToDictionaryAsync(row => row.SessionId, row => row.At, ct);

    public async Task<List<ExpectationLandRow>> ListPendingLandsAsync(CancellationToken ct) =>
        (await db.AgentTaskLandRequests.AsNoTracking()
            .Where(request => request.IsPending)
            .Select(request => new { request.Id, request.TaskId, request.State, request.LastProgressAt })
            .ToListAsync(ct))
        .Select(request => new ExpectationLandRow(request.Id, request.TaskId, request.State, request.LastProgressAt))
        .ToList();

    public Task<List<ExpectationTaskRow>> ListCapOccupantsAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(task => (task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
                && !task.CapacityWaitRetained
                && (task.RunnerId == null || task.RunnerId == ""))
            .Select(task => new ExpectationTaskRow(
                task.Id,
                task.CardId,
                task.ProjectId,
                task.ParentSessionId,
                task.Status,
                task.Role,
                task.RunnerId,
                task.RepoPath,
                task.CreatedAt,
                task.AgentSessionId,
                task.DispatchedAt,
                task.Result != null || task.ResultFilePath != null,
                task.RemoteWorktreePath != null))
            .ToListAsync(ct);

    public Task<List<Guid>> ListEligibleOutboxNoteIdsAsync(List<Guid> ids, Guid agentId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(note => ids.Contains(note.Id) && !note.IsLegacy
                && note.ConfirmedAt == null
                && note.State != LandNotificationState.Confirmed
                && note.State != LandNotificationState.NotRequired
                && note.State != LandNotificationState.LegacyUnverified
                && note.State != LandNotificationState.Canceled
                && note.ParentSessionId != null
                && db.AgentSessions.Any(session =>
                    session.Id == note.ParentSessionId && session.StandingAgentId == agentId))
            .Select(note => note.Id).ToListAsync(ct);

    public Task<List<Guid>> ListEligibleQueueNoteIdsAsync(List<Guid> ids, Guid agentId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(message => ids.Contains(message.Id) && message.SourceTaskId != null
                && (message.Origin == QueuedMessageOrigin.Delegation
                    || message.Origin == QueuedMessageOrigin.Check)
                && message.SourceLandNotificationId == null
                && (message.Origin != QueuedMessageOrigin.Delegation || message.NoteHeader != null)
                && (message.Origin != QueuedMessageOrigin.Check || message.ConversationKey != null)
                && message.Status != QueuedMessageStatus.Canceled
                && message.CanceledAt == null
                && db.AgentSessions.Any(session => session.Id == message.AgentSessionId
                    && session.StandingAgentId == agentId))
            .Select(message => message.Id).ToListAsync(ct);

    public Task<List<ExpectationNoteRow>> ListOutboxNotesAsync(Guid agentId, DateTime? cursorAt, Guid? cursorId,
        CancellationToken ct)
    {
        var outboxQuery = db.AgentTaskLandNotifications.AsNoTracking()
            .Where(note => !note.IsLegacy
                && note.ConfirmedAt == null
                && note.State != LandNotificationState.Confirmed
                && note.State != LandNotificationState.NotRequired
                && note.State != LandNotificationState.LegacyUnverified
                && note.State != LandNotificationState.Canceled
                && note.ParentSessionId != null
                && db.AgentSessions.Any(session =>
                    session.Id == note.ParentSessionId && session.StandingAgentId == agentId));
        if (cursorAt is { } outboxAt && cursorId is { } outboxId)
            outboxQuery = outboxQuery.Where(note => note.CreatedAt > outboxAt
                || (note.CreatedAt == outboxAt && note.Id.CompareTo(outboxId) > 0));
        return outboxQuery
            .OrderBy(note => note.CreatedAt)
            .ThenBy(note => note.Id)
            .Select(note => new ExpectationNoteRow(
                note.Id,
                note.TaskId,
                note.Kind,
                note.State,
                note.CreatedAt,
                note.ParentSessionId,
                note.LastErrorCode,
                note.QueueMessageId,
                note.Body,
                note.IsLegacy,
                note.CompletionSnapshotJson != null,
                note.CompletionDeliveryJson,
                note.ContentDigest))
            .Take(IExpectationSnapshotStore.NotePageSize + 1)
            .ToListAsync(ct);
    }

    public Task<Dictionary<Guid, ExpectationQueueRow>> MapQueueRowsAsync(List<Guid> queueIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(message => queueIds.Contains(message.Id))
            .Select(message => new ExpectationQueueRow(
                message.Id,
                message.AgentSessionId,
                message.Status,
                message.DeliveryAttempts,
                message.LastDeliveryBaselineSequence,
                message.LastDeliveryStartedAt, message.LastDeliveryGeneration))
            .ToDictionaryAsync(message => message.Id, ct);

    public async Task<List<ExpectationQueueNoteRow>> ListQueueNotesAsync(Guid agentId, DateTime? cursorAt, Guid? cursorId,
        CancellationToken ct)
    {
        var queueQuery = db.SessionQueuedMessages.AsNoTracking()
            .Where(message => message.SourceTaskId != null
                && (message.Origin == QueuedMessageOrigin.Delegation
                    || message.Origin == QueuedMessageOrigin.Check)
                && message.SourceLandNotificationId == null
                && (message.Origin != QueuedMessageOrigin.Delegation || message.NoteHeader != null)
                && (message.Origin != QueuedMessageOrigin.Check || message.ConversationKey != null)
                && message.Status != QueuedMessageStatus.Canceled
                && message.CanceledAt == null
                && db.AgentSessions.Any(session => session.Id == message.AgentSessionId
                    && session.StandingAgentId == agentId));
        if (cursorAt is { } queueAt && cursorId is { } queuePageId)
            queueQuery = queueQuery.Where(message => message.CreatedAt > queueAt
                || (message.CreatedAt == queueAt && message.Id.CompareTo(queuePageId) > 0));
        var rows = await queueQuery.OrderBy(message => message.CreatedAt).ThenBy(message => message.Id)
            .Select(message => new
            {
                message.Id,
                message.SourceTaskId,
                message.SourceLandNotificationId,
                message.AgentSessionId,
                message.Origin,
                message.ConversationKey,
                message.NoteHeader,
                message.Body,
                message.Status,
                message.DeliveryVerdict,
                message.CreatedAt,
                message.DeliveryAttempts,
                message.LastDeliveryBaselineSequence,
                message.LastDeliveryStartedAt,
            })
            .Take(IExpectationSnapshotStore.NotePageSize + 1)
            .ToListAsync(ct);
        return rows.Select(message => new ExpectationQueueNoteRow(message.Id, message.SourceTaskId,
            message.SourceLandNotificationId, message.AgentSessionId, message.Origin, message.ConversationKey,
            message.NoteHeader, message.Body, message.Status, message.DeliveryVerdict, message.CreatedAt,
            message.DeliveryAttempts, message.LastDeliveryBaselineSequence, message.LastDeliveryStartedAt)).ToList();
    }

    public Task<List<Guid>> ListPrunedSessionIdsAsync(List<Guid> sessionIds, DateTime pruneCutoff, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => sessionIds.Contains(session.Id)
                && (session.Status == SessionStatus.Stopped || session.Status == SessionStatus.Failed)
                && session.LastSeenAt < pruneCutoff
                && !db.TranscriptEntries.Any(entry => entry.AgentSessionId == session.Id))
            .Select(session => session.Id).ToListAsync(ct);

    public Task<List<string?>> ListCompletionDeliveryJsonAsync(List<Guid> taskIds, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .Where(note => taskIds.Contains(note.TaskId) && note.CompletionDeliveryJson != null)
            .Select(note => note.CompletionDeliveryJson)
            .ToListAsync(ct);

    public async Task<List<string?>?> ListReceiptPromptTextsAsync(ExpectationReceiptQuery query, CancellationToken ct) =>
        Prompts(query) is { } prompts ? await prompts.Select(entry => entry.Text).ToListAsync(ct) : null;

    public async Task<List<string>?> ListReceiptPromptTextsInOrderAsync(ExpectationReceiptQuery query, CancellationToken ct) =>
        Prompts(query) is { } prompts ? await prompts.OrderBy(p => p.Sequence).Select(p => p.Text!).ToListAsync(ct) : null;

    public Task<DateTime?> FindSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == sessionId).Select(s => (DateTime?)s.StartedAt).SingleOrDefaultAsync(ct);

    public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    private IQueryable<TranscriptEntry>? Prompts(ExpectationReceiptQuery query) =>
        LandNoteReceipt.Prompts(db.TranscriptEntries.AsNoTracking(), query.Session, query.IsLegacy, query.Kind,
            query.BaselineSequence, query.DeliveryStartedAt, query.ClockToleranceSeconds);
}
