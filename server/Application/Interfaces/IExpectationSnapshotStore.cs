using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>ExpectationSnapshotReader</c>'s board snapshot. Open tasks
/// are Queued, Dispatched, Working or Blocked; live sessions (for the backlog) are Starting, Running or Stopping.
/// <see cref="Progress"/> is the task-progress store over the same context, for the stall verdict.
/// </summary>
public interface IExpectationSnapshotStore
{
    /// <summary>The note page size; a constant, so each page still takes one past it as a SQL literal.</summary>
    const int NotePageSize = 100;

    ITaskProgressStore Progress { get; }

    /// <summary>The board's id, project and archive stamp, or null (a single-row read).</summary>
    Task<ExpectationBoardRow?> FindBoardAsync(Guid boardId, CancellationToken ct);

    /// <summary>The cards on the board or on any board of the project, with their board's project.</summary>
    Task<List<ExpectationCardBindingRow>> ListCardBindingsAsync(Guid boardId, Guid projectId, CancellationToken ct);

    /// <summary>
    /// The open tasks, and the tasks dispatched in (<paramref name="windowStart"/>, <paramref name="asOf"/>], on one of
    /// <paramref name="cardIds"/> or cardless on the project (only cardless on the project when there is no card).
    /// </summary>
    Task<List<ExpectationTaskRow>> ListScopedTasksAsync(List<Guid> cardIds, Guid projectId, DateTime windowStart,
        DateTime asOf, CancellationToken ct);

    /// <summary>The standing agent of each of <paramref name="sessionIds"/> that exists.</summary>
    Task<Dictionary<Guid, Guid?>> MapStandingAgentsAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>The dispatch-stint events (Dispatched, Created, Retried, Escalated, Rerouted, Held, HeldAged) of the tasks at or before <paramref name="asOf"/>.</summary>
    Task<List<ExpectationEventRow>> ListStintEventsAsync(List<Guid> taskIds, DateTime asOf, CancellationToken ct);

    /// <summary>The directive's watch state, or null.</summary>
    Task<ExpectationWatchState?> FindWatchStateAsync(string directiveId, CancellationToken ct);

    /// <summary>The directive's unresolved episodes under <paramref name="configDigest"/>.</summary>
    Task<List<ExpectationOpenEpisodeRow>> ListOpenEpisodesAsync(string directiveId, string configDigest, CancellationToken ct);

    /// <summary>The board's unarchived Backlog cards with their external ref, without an open blocker.</summary>
    Task<List<Card>> ListBacklogCardsAsync(Guid boardId, CancellationToken ct);

    /// <summary>The cards among <paramref name="cardIds"/> with a live session (one id per session).</summary>
    Task<List<Guid>> ListLiveSessionCardIdsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>The cards among <paramref name="cardIds"/> with an open task (one id per task).</summary>
    Task<List<Guid>> ListOpenTaskCardIdsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>The status of each of <paramref name="sessionIds"/> that exists.</summary>
    Task<Dictionary<Guid, SessionStatus>> MapSessionStatusesAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>Each task's latest non-Check event at or before <paramref name="asOf"/>.</summary>
    Task<Dictionary<Guid, DateTime>> MapLastTaskActivityAsync(List<Guid> taskIds, DateTime asOf, CancellationToken ct);

    /// <summary>Each session's latest transcript time, not counting expectation nudges and acks.</summary>
    Task<Dictionary<Guid, DateTime>> MapLastTranscriptActivityAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>Every pending land request's progress clock.</summary>
    Task<List<ExpectationLandRow>> ListPendingLandsAsync(CancellationToken ct);

    /// <summary>The dispatcher's counted local cap population: non-specialist Dispatched or Working, not capacity-retained, no runner.</summary>
    Task<List<ExpectationTaskRow>> ListCapOccupantsAsync(CancellationToken ct);

    /// <summary>The ids among <paramref name="ids"/> of debt-eligible outbox notes to sessions <paramref name="agentId"/> stands in.</summary>
    Task<List<Guid>> ListEligibleOutboxNoteIdsAsync(List<Guid> ids, Guid agentId, CancellationToken ct);

    /// <summary>The ids among <paramref name="ids"/> of debt-eligible queue notes to sessions <paramref name="agentId"/> stands in.</summary>
    Task<List<Guid>> ListEligibleQueueNoteIdsAsync(List<Guid> ids, Guid agentId, CancellationToken ct);

    /// <summary>One page (one past <see cref="NotePageSize"/>) of debt-eligible outbox notes after the cursor, oldest first.</summary>
    Task<List<ExpectationNoteRow>> ListOutboxNotesAsync(Guid agentId, DateTime? cursorAt, Guid? cursorId, CancellationToken ct);

    /// <summary>The keyed queue rows among <paramref name="queueIds"/>.</summary>
    Task<Dictionary<Guid, ExpectationQueueRow>> MapQueueRowsAsync(List<Guid> queueIds, CancellationToken ct);

    /// <summary>One page (one past <see cref="NotePageSize"/>) of debt-eligible queue notes after the cursor, oldest first.</summary>
    Task<List<ExpectationQueueNoteRow>> ListQueueNotesAsync(Guid agentId, DateTime? cursorAt, Guid? cursorId, CancellationToken ct);

    /// <summary>The stopped or failed sessions among <paramref name="sessionIds"/> last seen before the cutoff with no transcript left.</summary>
    Task<List<Guid>> ListPrunedSessionIdsAsync(List<Guid> sessionIds, DateTime pruneCutoff, CancellationToken ct);

    /// <summary>The completion delivery snapshots of the land notes of <paramref name="taskIds"/> that have one.</summary>
    Task<List<string?>> ListCompletionDeliveryJsonAsync(List<Guid> taskIds, CancellationToken ct);

    /// <summary>
    /// The texts of the candidate receipt prompts (CARD-0641's <c>LandNoteReceipt.Prompts</c>), in no particular order, or
    /// null when the row has no delivery floor.
    /// </summary>
    Task<List<string?>?> ListReceiptPromptTextsAsync(ExpectationReceiptQuery query, CancellationToken ct);

    /// <summary>As <see cref="ListReceiptPromptTextsAsync"/>, in sequence order.</summary>
    Task<List<string>?> ListReceiptPromptTextsInOrderAsync(ExpectationReceiptQuery query, CancellationToken ct);

    /// <summary>The session's start, or null when there is no such session.</summary>
    Task<DateTime?> FindSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The whole queue row, untracked, or null.</summary>
    Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid id, CancellationToken ct);

    /// <summary>The session, untracked, or null.</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);
}

public sealed record ExpectationBoardRow(Guid Id, Guid ProjectId, DateTime? ArchivedAt);

public sealed record ExpectationCardBindingRow(Guid Id, Guid BoardId, Guid ProjectId);

public sealed record ExpectationTaskRow(
    Guid Id,
    Guid? CardId,
    Guid? ProjectId,
    Guid? ParentSessionId,
    AgentTaskStatus Status,
    AgentTaskRole Role,
    string? RunnerId,
    string? RepoPath,
    DateTime CreatedAt,
    Guid? AgentSessionId = null,
    DateTime? DispatchedAt = null,
    bool HasReport = false,
    bool RemotePrepared = false);

public sealed record ExpectationEventRow(Guid Id, Guid TaskId, AgentTaskEventType Type, DateTime At, string Detail);

public sealed record ExpectationOpenEpisodeRow(ExpectationEpisodeKind Kind, string SubjectKey, DateTime FirstObservedAt,
    string Evidence);

public sealed record ExpectationLandRow(Guid Id, Guid TaskId, LandRequestState State, DateTime LastProgressAt);

public sealed record ExpectationNoteRow(
    Guid Id,
    Guid TaskId,
    LandNotificationKind Kind,
    LandNotificationState State,
    DateTime CreatedAt,
    Guid? ParentSessionId,
    string? LastErrorCode,
    Guid? QueueMessageId,
    string Body,
    bool IsLegacy,
    bool HasCompletionSnapshot,
    string? CompletionDeliveryJson,
    string? ContentDigest);

public sealed record ExpectationQueueRow(
    Guid Id,
    Guid AgentSessionId,
    QueuedMessageStatus Status,
    int DeliveryAttempts,
    long? LastDeliveryBaselineSequence,
    DateTime? LastDeliveryStartedAt, DateTime? LastDeliveryGeneration);

public sealed record ExpectationQueueNoteRow(
    Guid Id,
    Guid? SourceTaskId,
    Guid? SourceLandNotificationId,
    Guid AgentSessionId,
    QueuedMessageOrigin Origin,
    string? ConversationKey,
    string? NoteHeader,
    string Body,
    QueuedMessageStatus Status,
    DeliveryVerdict? DeliveryVerdict,
    DateTime CreatedAt,
    int DeliveryAttempts,
    long? LastDeliveryBaselineSequence,
    DateTime? LastDeliveryStartedAt);

/// <summary>The arguments of CARD-0641's receipt prompt query.</summary>
public sealed record ExpectationReceiptQuery(Guid Session, bool IsLegacy, LandNotificationKind Kind, long? BaselineSequence,
    DateTime? DeliveryStartedAt, int ClockToleranceSeconds);
