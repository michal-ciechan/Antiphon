using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and adds behind <c>CheckCompactionContinuationService</c>, on the scope's
/// context. Episodes, supervision states, sessions, seat tasks and their queue rows, and land notifications that the
/// service changes are read tracked; every other read is untracked. Changes are saved through the scope's
/// <see cref="IUnitOfWork"/>. <see cref="Notices"/>, <see cref="LandFacts"/> and <see cref="Ownership"/> are the stores
/// over the same context that the failure notice, the completion note and the standing ownership read used before.
/// </summary>
public interface ICheckCompactionContinuationStore
{
    ITaskSupervisionNoticeWriterStore Notices { get; }

    ILandCompletionFactsStore LandFacts { get; }

    IStandingSessionOwnershipStore Ownership { get; }

    /// <summary>The ids of every standing-specialist seat.</summary>
    Task<List<Guid>> ListSeatIdsAsync(CancellationToken ct);

    /// <summary>The ids of the episodes in an unresolved state.</summary>
    Task<List<Guid>> ListUnresolvedEpisodeIdsAsync(CancellationToken ct);

    /// <summary>The episode, tracked, or null (first row).</summary>
    Task<CheckCompactionRecovery?> FindEpisodeTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The seat's episode for this session generation and boundary, tracked, or null (first row).</summary>
    Task<CheckCompactionRecovery?> FindEpisodeTrackedAsync(Guid seatId, Guid sessionId, DateTime acceptedStartedAt,
        string boundaryIdentity, CancellationToken ct);

    /// <summary>Re-reads the tracked episode's values from the database.</summary>
    Task ReloadEpisodeAsync(CheckCompactionRecovery episode, CancellationToken ct);

    void AddEpisode(CheckCompactionRecovery episode);

    /// <summary>Whether an unresolved episode holds the agent's automatic restart (CheckCompactionAdmission).</summary>
    Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct);

    Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct);

    Task<AgentSupervisionState?> FindSupervisionStateTrackedAsync(Guid agentId, CancellationToken ct);

    void AddSupervisionState(AgentSupervisionState state);

    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindSessionTrackedAsync(Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct);

    /// <summary>The seat's Dispatched, Working, Blocked or Queued tasks' role and card.</summary>
    Task<List<CheckCompactionOpenTaskRow>> ListOpenSeatTasksAsync(Guid seatId, CancellationToken ct);

    /// <summary>The delivery facts of the session's Pending queue rows.</summary>
    Task<List<CheckCompactionPendingRow>> ListPendingQueueFactsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether any Check task ran on the session.</summary>
    Task<bool> HasCheckTaskAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The ids of the Check tasks on the session.</summary>
    Task<List<Guid>> ListCheckTaskIdsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Whether an uncleared model hold on <paramref name="kind"/> names <paramref name="alias"/> or the whole kind and has
    /// no end or ends after <paramref name="now"/>.
    /// </summary>
    Task<bool> HasModelHoldAsync(AgentKind kind, string alias, DateTime now, CancellationToken ct);

    /// <summary>Whether the provider of <paramref name="kind"/> is not admitting before <paramref name="now"/>.</summary>
    Task<bool> HasProviderHoldAsync(AgentKind kind, DateTime now, CancellationToken ct);

    /// <summary>
    /// Whether an API error recovery after the session's last UserPrompt was resolved as a terminal capacity hold (the
    /// SessionMessageQueueService.HasTerminalCapacityHoldAsync reading).
    /// </summary>
    Task<bool> HasTerminalCapacityHoldAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether the session has an unresolved NeedsHuman API error recovery.</summary>
    Task<bool> HasUnresolvedNeedsHumanAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The transcript working read for the session, tagged with <paramref name="caller"/>.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>The bodies of the session's sent Ui, Channel and Scheduled queue rows.</summary>
    Task<List<string>> ListHumanSentBodiesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's transcript row count, then (only when there are rows) its maximum sequence and summed text
    /// length, as three queries.
    /// </summary>
    Task<CheckCompactionTranscriptStamp> ReadTranscriptStampAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's transcript rows without text, in sequence order.</summary>
    Task<List<CheckCompactionSlimRow>> ListSlimTranscriptAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's CompactBoundary texts.</summary>
    Task<List<CheckCompactionTextRow>> ListCompactBoundaryTextsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's UserPrompt texts containing <paramref name="interruptPrefix"/> (a parameter).</summary>
    Task<List<CheckCompactionTextRow>> ListInterruptPromptTextsAsync(Guid sessionId, string interruptPrefix, CancellationToken ct);

    /// <summary>The session's UserPrompt texts, after <paramref name="afterSequence"/> when one is given.</summary>
    Task<List<CheckCompactionTextRow>> ListUserPromptTextsAsync(Guid sessionId, long? afterSequence, CancellationToken ct);

    /// <summary>The newest successful Check with a result on the session created at or after <paramref name="since"/>.</summary>
    Task<AgentTask?> FindLatestUsefulCheckAsync(Guid sessionId, DateTime since, CancellationToken ct);

    /// <summary>The session's newest UserPrompt containing <paramref name="marker"/>.</summary>
    Task<TranscriptEntry?> FindLatestPromptWithMarkerAsync(Guid sessionId, string marker, CancellationToken ct);

    /// <summary>Whether a TurnEnd follows <paramref name="sequence"/> on the session.</summary>
    Task<bool> HasTurnEndAfterAsync(Guid sessionId, long sequence, CancellationToken ct);

    /// <summary>
    /// The specialist attempt that ran <paramref name="checkTaskId"/> and won its Check request, with that request, when
    /// the request names a checked task and a caller message (first row).
    /// </summary>
    Task<CheckCompactionCorrelatedRequest?> FindWinningCheckRequestAsync(Guid checkTaskId, CancellationToken ct);

    /// <summary>The non-empty Sent Check note <paramref name="messageId"/> on the parent session about the subject.</summary>
    Task<SessionQueuedMessage?> FindCallerNoteAsync(Guid? messageId, Guid parentSessionId, Guid subjectTaskId, CancellationToken ct);

    /// <summary>The session's UserPrompts with text after <paramref name="floor"/>, in sequence order.</summary>
    Task<List<TranscriptEntry>> ListUserPromptsAfterAsync(Guid sessionId, long floor, CancellationToken ct);

    /// <summary>The seat's Dispatched or Working Check tasks on the session, tracked.</summary>
    Task<List<AgentTask>> ListSeatOccupantsTrackedAsync(Guid seatId, Guid sessionId, CancellationToken ct);

    /// <summary>The session's queue rows whose body contains <paramref name="token"/>, tracked.</summary>
    Task<List<SessionQueuedMessage>> ListMessagesContainingTrackedAsync(Guid sessionId, string token, CancellationToken ct);

    /// <summary>The ids of the seat's Check tasks on the session that failed with a retired-generation or stalled code.</summary>
    Task<List<Guid>> ListRetiredBriefTaskIdsAsync(Guid seatId, Guid sessionId, CancellationToken ct);

    /// <summary>The session's Pending queue rows whose body contains <paramref name="token"/>, tracked.</summary>
    Task<List<SessionQueuedMessage>> ListPendingMessagesContainingTrackedAsync(Guid sessionId, string token, CancellationToken ct);

    /// <summary>The seat's legacy Check note publications for this interpreter session and interpretation.</summary>
    Task<List<LegacyCheckNotePublication>> ListLegacyPublicationsAsync(Guid seatId, Guid interpreterSessionId,
        Guid interpretationTaskId, CancellationToken ct);

    /// <summary>The newest queue row for the land notification.</summary>
    Task<SessionQueuedMessage?> FindLatestQueuedForNotificationAsync(Guid notificationId, CancellationToken ct);

    /// <summary>The land notification, tracked, or null (first row).</summary>
    Task<AgentTaskLandNotification?> FindLandNotificationTrackedAsync(Guid notificationId, CancellationToken ct);

    void AddTaskEvent(AgentTaskEvent taskEvent);

    void AddLandNotification(AgentTaskLandNotification notification);

    void AddIncident(AgentIncident incident);
}

public sealed record CheckCompactionOpenTaskRow(AgentTaskRole Role, Guid? CardId);

public sealed record CheckCompactionPendingRow(QueuedMessageOrigin Origin, int DeliveryAttempts, DateTime? LastDeliveryStartedAt,
    long? LastDeliveryBaselineSequence, DeliveryVerdict? DeliveryVerdict, DateTime? SentAt);

public sealed record CheckCompactionTranscriptStamp(int Count, long MaxSequence, long TextChars);

public sealed record CheckCompactionSlimRow(long Sequence, string Kind, DateTime? Timestamp, DateTime CreatedAt, string? Uuid,
    string? ToolUseId);

public sealed record CheckCompactionTextRow(long Sequence, string? Text);

public sealed record CheckCompactionCorrelatedRequest(SpecialistAttempt Attempt, SpecialistRequest Request);
