using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>AttentionService</c>'s ChannelOutbound, Supervision,
/// Leaks, Seats and TaskInputs partials, on the service's own context. Every read keeps the query, order and Take it
/// had in the partial; the projections that were anonymous types are the row records below, still projected in SQL.
/// The main <c>AttentionService.cs</c> still reads the context directly (a later batch).
/// </summary>
public interface IAttentionStore
{
    /// <summary>The weak-arm prompt probe page (two user prompts decide a weak episode).</summary>
    const int WeakArmPromptProbeRows = 2;

    /// <summary>The weak-arm assistant page read after the receipt.</summary>
    const int WeakArmAssistantRowBound = 8;

    /// <summary>The weak-arm failure-phrase page.</summary>
    const int WeakArmPhraseProbeRows = 8;

    /// <summary>The failure-ownership reads, on the same context.</summary>
    IFailedTaskSessionOwnershipStore FailedOwnership { get; }

    /// <summary>The transcript-derived working state of each session, attributed to <paramref name="caller"/>.</summary>
    Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(
        IReadOnlyCollection<Guid> sessionIds, string caller, CancellationToken ct);

    // ChannelOutbound

    /// <summary>The first 100 Held, Failed or PublishUncertain outbound deliveries by creation, with their channel.</summary>
    Task<List<ChannelOutboundDelivery>> ListOpenOutboundDeliveriesAsync(CancellationToken ct);

    // Supervision

    /// <summary>The first 32 Pending or Superseded LateFailedParent notices by creation then id.</summary>
    Task<List<TaskSupervisionNotice>> ListLateFailedNoticesAsync(CancellationToken ct);

    // Leaks

    /// <summary>The parks bound to a seat release whose sync is required, keyed by that release.</summary>
    Task<Dictionary<Guid, AgentTaskPark>> LoadSeatReleaseParksAsync(CancellationToken ct);

    /// <summary>The releases not yet confirmed, confirmed since <paramref name="candidatesSince"/>, or in <paramref name="syncDebt"/>.</summary>
    Task<List<RunnerSeatRelease>> ListSeatReleasesAsync(DateTime candidatesSince, Guid[] syncDebt, CancellationToken ct);

    /// <summary>The given tasks' card, attempt and status, keyed by task.</summary>
    Task<Dictionary<Guid, AttentionReleaseTaskRow>> LoadReleaseTasksAsync(Guid[] taskIds, CancellationToken ct);

    /// <summary>The given cards' boards, keyed by card.</summary>
    Task<Dictionary<Guid, AttentionCardBoardRow>> LoadCardBoardsAsync(Guid[] cardIds, CancellationToken ct);

    /// <summary>The unreleased pool delegates: not AlwaysOn, unboarded, not specialist, not Stopped, not idle, with a pointer.</summary>
    Task<List<Agent>> ListUnreleasedPoolDelegatesAsync(CancellationToken ct);

    /// <summary>The given sessions that are unended and Starting, Running or Stopping, keyed by session.</summary>
    Task<Dictionary<Guid, AgentSession>> LoadLivePoolSessionsAsync(List<Guid> ids, CancellationToken ct);

    /// <summary>The tasks of the given agents, projected to what the pool release check reads.</summary>
    Task<List<AttentionPoolTaskRow>> ListPoolAgentTasksAsync(List<Guid> agentIds, CancellationToken ct);

    /// <summary>The cardless live sessions started before <paramref name="cutoff"/> with no open task.</summary>
    Task<List<AgentSession>> ListUnownedSessionCandidatesAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>Every agent's persistent session pointer, where one is set.</summary>
    Task<List<string?>> ListSessionPointersAsync(CancellationToken ct);

    /// <summary>Every agent with a persistent session pointer, with that pointer.</summary>
    Task<List<AttentionSessionPointerRow>> ListSessionPointerOwnersAsync(CancellationToken ct);

    /// <summary>The pending slot-release intents created before <paramref name="cutoff"/>, grouped by session.</summary>
    Task<Dictionary<Guid, AttentionPendingReleaseDebt>> LoadPendingReleaseDebtAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>The sessions Stopping since before <paramref name="cutoff"/> or in <paramref name="pendingIds"/>, keyed by session.</summary>
    Task<Dictionary<Guid, AgentSession>> LoadStopStuckSessionsAsync(DateTime cutoff, List<Guid> pendingIds, CancellationToken ct);

    /// <summary>The given sessions' agent kinds, keyed by session.</summary>
    Task<Dictionary<Guid, string>> LoadSessionKindsAsync(List<Guid> ids, CancellationToken ct);

    // Seats

    /// <summary>The distinct sessions in <paramref name="held"/> statuses, started, bound to a Failed task.</summary>
    Task<List<Guid>> ListFailedTaskHeldSessionIdsAsync(SessionStatus[] held, CancellationToken ct);

    /// <summary>The given sessions, keyed by session.</summary>
    Task<Dictionary<Guid, AgentSession>> LoadSessionsAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>The given tasks, keyed by task.</summary>
    Task<Dictionary<Guid, AgentTask>> LoadTasksAsync(List<Guid> ownerIds, CancellationToken ct);

    /// <summary>The FailureDelegate notices of the given tasks.</summary>
    Task<List<TaskSupervisionNotice>> ListFailureDelegateNoticesAsync(List<Guid> ownerIds, CancellationToken ct);

    /// <summary>Every PooledSessionWorkingPastTtl incident with a session.</summary>
    Task<List<AgentIncident>> ListPooledWorkingPastTtlIncidentsAsync(CancellationToken ct);

    /// <summary>The sessions among <paramref name="sessionIds"/> with an open (Queued to Blocked) task, one row per task.</summary>
    Task<List<Guid>> ListSessionsWithOpenTasksAsync(List<Guid> sessionIds, CancellationToken ct);

    // TaskInputs

    /// <summary>The Refined or Replied events with an input body of the given tasks, keyed by event.</summary>
    Task<Dictionary<Guid, AttentionTaskInputEventRow>> LoadTaskInputEventsAsync(Guid[] taskIds, CancellationToken ct);

    /// <summary>
    /// The Delegation queue rows of the given sessions keyed by one of <paramref name="inputKeys"/>, or legacy keyless
    /// refinement rows naming a .md file, by sequence.
    /// </summary>
    Task<List<AttentionTaskInputQueueRow>> ListTaskInputQueueRowsAsync(
        Guid[] sessionIds, string[] inputKeys, CancellationToken ct);

    /// <summary>
    /// The session's user prompts and assistant text from the first user prompt LIKE one of <paramref name="patterns"/>
    /// (escape <c>!</c>), by sequence.
    /// </summary>
    Task<List<AttentionTranscriptRow>> ListStrongInputWindowAsync(Guid sessionId, string[] patterns, CancellationToken ct);

    /// <summary>The Delegation queue bodies of the given sessions.</summary>
    Task<List<AttentionDelegationBodyRow>> ListDelegationBodiesAsync(Guid[] relevantSessionIds, CancellationToken ct);

    /// <summary>The session's first <see cref="WeakArmPromptProbeRows"/> non-null user prompts.</summary>
    Task<List<AttentionPromptHeaderRow>> ListWeakArmPromptsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's first <see cref="WeakArmAssistantRowBound"/> assistant rows after <paramref name="receipt"/>.</summary>
    Task<List<AttentionTranscriptRow>> ListWeakArmAssistantsAsync(Guid sessionId, AttentionTranscriptRow receipt, CancellationToken ct);

    /// <summary>
    /// The session's first <see cref="WeakArmPhraseProbeRows"/> assistant rows after <paramref name="after"/> whose text
    /// contains one of <paramref name="phrases"/> (ILIKE).
    /// </summary>
    Task<List<AttentionTranscriptRow>> ListWeakArmPhraseRowsAsync(
        Guid sessionId, long after, IReadOnlyList<string> phrases, CancellationToken ct);

    /// <summary>The session's user prompts and assistant text from <paramref name="receipt"/> on, by sequence.</summary>
    Task<List<AttentionTranscriptRow>> ListWeakArmFullWindowAsync(Guid sessionId, AttentionTranscriptRow receipt, CancellationToken ct);
}

public sealed record AttentionReleaseTaskRow(Guid Id, Guid? CardId, int Attempt, AgentTaskStatus Status);

public sealed record AttentionCardBoardRow(Guid Id, Guid BoardId);

public sealed record AttentionPoolTaskRow(
    Guid Id, Guid? AgentId, AgentTaskStatus Status, DateTime? CompletedAt, Guid? SourceLandingOperationId);

public sealed record AttentionSessionPointerRow(Guid Id, string? PersistentSessionId);

/// <summary>One session's pending slot-release intents: how many, how many are deferred kills, and the oldest.</summary>
public sealed record AttentionPendingReleaseDebt(Guid SessionId, int Count, int Kills, AgentIncident Oldest);

public sealed record AttentionTaskInputEventRow(Guid Id, Guid AgentTaskId, Guid? AgentSessionId, AgentTaskEventType Type);

public sealed record AttentionTaskInputQueueRow(Guid Id, Guid AgentSessionId, long Sequence,
    string Body, string? ConversationKey, string? RemoteSpillRelativePath);

public sealed record AttentionTranscriptRow(long Sequence, string Kind, string? Text, DateTime At);

public sealed record AttentionPromptHeaderRow(long Sequence, string Kind, DateTime At);

public sealed record AttentionDelegationBodyRow(Guid AgentSessionId, string Body);
