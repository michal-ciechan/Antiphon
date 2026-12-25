using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and writes behind <c>ChannelReplyDispatcher</c>, on the context of the scope
/// each dispatcher step opens. "Open correlations" are the Sent, unsettled, uncaptured Channel rows with a non-review
/// conversation key. Reads are untracked unless named tracked or the dispatcher used to read them tracked (the owning
/// prompt's final read, the open and stale correlations, the API-error stub, the TTL prompt and turn-end candidates, the
/// unsettled machine rows and the implied bundle tasks). The three closing and settling updates stay set-based SQL here.
/// <see cref="TerminalTranscript"/>, <see cref="GrokRules"/>, <see cref="Failures"/> and <see cref="Work"/> are the
/// stores and unit of work over the same context the dispatcher built before.
/// </summary>
public interface IChannelReplyStore
{
    /// <summary>Equals <c>ChannelOutboundDiscoveryService.PageSize</c>; a SQL literal.</summary>
    const int DiscoveryPageSize = 32;

    /// <summary>Equals <c>SessionRuntimeActionCoordinator.PageSize</c>; a SQL literal.</summary>
    const int ActionPageSize = 128;

    IChannelOutboundTerminalTranscriptStore TerminalTranscript { get; }

    IGrokRulesStore GrokRules { get; }

    IChannelOutboundFailureStore Failures { get; }

    IUnitOfWork Work { get; }

    // ---- correlations ------------------------------------------------------------------------------------------

    /// <summary>How many open correlations the session has.</summary>
    Task<int> CountOpenCorrelationsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's open correlations among <paramref name="ids"/>, untracked, unordered.</summary>
    Task<List<SessionQueuedMessage>> ListOpenCorrelationsAsync(Guid sessionId, Guid[] ids, CancellationToken ct);

    /// <summary>The session's open correlations among <paramref name="messageIds"/>, untracked, in sequence order.</summary>
    Task<List<SessionQueuedMessage>> ListOpenCorrelationsInOrderAsync(Guid sessionId, IReadOnlyCollection<Guid> messageIds,
        CancellationToken ct);

    /// <summary>The session's open correlations, tracked, in sequence order.</summary>
    Task<List<SessionQueuedMessage>> ListOpenCorrelationsTrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The open correlations sent (or created) before <paramref name="cutoff"/>, only the session's when one is given,
    /// tracked, in sequence order.
    /// </summary>
    Task<List<SessionQueuedMessage>> ListStaleCorrelationsTrackedAsync(DateTime cutoff, Guid? sessionId, CancellationToken ct);

    /// <summary>Whether the row is still an open correlation.</summary>
    Task<bool> IsOpenCorrelationAsync(Guid messageId, CancellationToken ct);

    /// <summary>Settles the rows that are still unsettled, uncaptured and not discovery-closed (set-based).</summary>
    Task SettleCorrelationsAsync(Guid[] ids, DateTime settledAt, CancellationToken ct);

    /// <summary>The session's newest Channel conversation key.</summary>
    Task<string?> FindNewestConversationKeyAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's Sent, attempted Channel rows (settled included) delivered before the prompt: a baseline below
    /// <paramref name="promptSequence"/>, or no baseline and a start at or before <paramref name="latestStart"/>.
    /// </summary>
    Task<List<SessionQueuedMessage>> ListChannelMatchCandidatesAsync(Guid sessionId, long promptSequence,
        DateTime? latestStart, CancellationToken ct);

    /// <summary>
    /// The session's Sent, attempted Delegation, Check, System and Scheduled rows delivered before the prompt, by the
    /// same floors (the start is LastDeliveryStartedAt alone).
    /// </summary>
    Task<List<SessionQueuedMessage>> ListMachineMatchCandidatesAsync(Guid sessionId, long promptSequence,
        DateTime? latestStart, CancellationToken ct);

    /// <summary>The session's Sent, unsettled, uncaptured machine-origin rows, tracked, in sequence order.</summary>
    Task<List<SessionQueuedMessage>> ListUnsettledMachineRowsTrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's newest Sent Channel row with a conversation key before <paramref name="beforeSequence"/> whose
    /// delivery started at or before <paramref name="injectionAt"/>.
    /// </summary>
    Task<SessionQueuedMessage?> FindOriginalMachineContextAsync(Guid sessionId, long beforeSequence, DateTime injectionAt,
        CancellationToken ct);

    /// <summary>Whether such an earlier Sent Channel context exists (the discovery's eligibility read).</summary>
    Task<bool> HasOriginalMachineContextAsync(Guid sessionId, long beforeSequence, DateTime injectionAt, CancellationToken ct);

    /// <summary>
    /// Closes the source's discovery when it is still uncaptured, unsettled and open, and either a next prompt is known
    /// or its session is still Stopped or Failed at <paramref name="terminalGeneration"/> (set-based).
    /// </summary>
    Task CloseDiscoveryAsync(Guid sourceId, long? next, DateTime? terminalGeneration, DateTime closedAt, CancellationToken ct);

    /// <summary>Whether the source is captured, settled or discovery-closed.</summary>
    Task<bool> IsSourceResolvedAsync(Guid sourceId, CancellationToken ct);

    // ---- transcript --------------------------------------------------------------------------------------------

    /// <summary>TranscriptTurnWindow.FindActionBoundaryAsync on this context.</summary>
    Task<long?> FindActionBoundaryAsync(Guid sessionId, long triggerSequence, CancellationToken ct);

    /// <summary>TranscriptTurnWindow.FindOwningPromptAsync on this context (its final read is tracked).</summary>
    Task<TranscriptEntry?> FindOwningPromptAsync(Guid sessionId, long turnEndSequence, CancellationToken ct);

    /// <summary>TranscriptTurnWindow.FindNextTurnOpeningPromptSeqAsync on this context.</summary>
    Task<long?> FindNextTurnOpeningPromptSeqAsync(Guid sessionId, long promptSequence, CancellationToken ct);

    /// <summary>
    /// CARD-0374: the newest ApiErrorRecovery stub sequence on the session below <paramref name="beforeSequence"/>,
    /// resolved rows included (a Replaced or Superseded row still names its dead turn).
    /// </summary>
    Task<long?> FindLatestApiErrorRecoveryStubAsync(Guid sessionId, long beforeSequence, CancellationToken ct);

    /// <summary>
    /// CARD-2694: the newest typed relaunch continue row (one with a ResumesPromptSequence) whose delivery
    /// baseline is below <paramref name="promptSequence"/>, untracked; null when there is none.
    /// </summary>
    Task<SessionQueuedMessage?> FindResumeContinueRowAsync(Guid sessionId, long promptSequence, CancellationToken ct);

    /// <summary>The session's highest transcript sequence.</summary>
    Task<long?> FindLastSequenceAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's highest TurnEnd sequence.</summary>
    Task<long?> FindLastTurnEndSequenceAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's UserPrompt and QueuedUserPrompt rows after <paramref name="after"/> and at or before
    /// <paramref name="through"/>, untracked, in sequence order, at most <see cref="DiscoveryPageSize"/>.
    /// </summary>
    Task<List<TranscriptEntry>> ListPromptPageAsync(Guid sessionId, long after, long through, CancellationToken ct);

    /// <summary>The same page with no upper bound.</summary>
    Task<List<TranscriptEntry>> ListPromptPageAsync(Guid sessionId, long after, CancellationToken ct);

    /// <summary>
    /// The first TurnEnd after <paramref name="promptSequence"/>, at or before <paramref name="through"/> and before
    /// <paramref name="next"/> when one is known.
    /// </summary>
    Task<long?> FindTurnEndAsync(Guid sessionId, long promptSequence, long? next, long through, CancellationToken ct);

    /// <summary>The first TurnEnd after <paramref name="promptSequence"/> and before <paramref name="next"/> when one is known.</summary>
    Task<long?> FindTurnEndAsync(Guid sessionId, long promptSequence, long? next, CancellationToken ct);

    /// <summary>Every TurnEnd after the prompt and before <paramref name="next"/> when known, tracked, in order.</summary>
    Task<List<TranscriptEntry>> ListTurnEndsTrackedAsync(Guid sessionId, long promptSequence, long? next, CancellationToken ct);

    /// <summary>The session's UserPrompt and QueuedUserPrompt rows, tracked, in sequence order.</summary>
    Task<List<TranscriptEntry>> ListPromptCandidatesTrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's AssistantText rows after <paramref name="afterSequence"/> and before <paramref name="cap"/> when one
    /// is given, in sequence order.
    /// </summary>
    Task<List<ChannelReplyTurnWindowRow>> ListTurnWindowAsync(Guid sessionId, long afterSequence, long? cap, CancellationToken ct);

    /// <summary>Whether an API-error TurnEnd follows the prompt (before <paramref name="cap"/> when given).</summary>
    Task<bool> HasApiErrorTurnEndAsync(Guid sessionId, long promptSequence, long? cap, CancellationToken ct);

    /// <summary>The newest API-error TurnEnd after the prompt (before <paramref name="cap"/> when given), tracked.</summary>
    Task<TranscriptEntry?> FindLatestApiErrorTurnEndTrackedAsync(Guid sessionId, long promptSequence, long? cap, CancellationToken ct);

    /// <summary>The text of the stub's same-uuid API-error AssistantText (first by sequence), as ApiErrorStubText reads it.</summary>
    Task<string?> FindApiErrorAssistantTextAsync(Guid sessionId, string stubUuid, CancellationToken ct);

    // ---- routing -----------------------------------------------------------------------------------------------

    /// <summary>The catalog row's reply handle, or null when there is no catalog row (first row).</summary>
    Task<ChannelReplyCatalogRow?> FindCatalogReplyHandleAsync(string provider, string externalId, CancellationToken ct);

    /// <summary>The catalog row, untracked, or null (first row).</summary>
    Task<ChatChannel?> FindChatChannelAsync(string provider, string externalId, CancellationToken ct);

    Task<bool> HasChatChannelAsync(string provider, string externalId, CancellationToken ct);

    /// <summary>The envelopes of the inbounds among <paramref name="inboundIds"/> that have one.</summary>
    Task<List<ChannelReplyEnvelopeRow>> ListInboundEnvelopesAsync(Guid[] inboundIds, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    // ---- durable and direct tails ------------------------------------------------------------------------------

    /// <summary>
    /// The ids of the session's open captured main or machine roots with a reservation, oldest first, at most
    /// <see cref="DiscoveryPageSize"/>.
    /// </summary>
    Task<List<Guid>> ListDurableRootIdsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The delivery, untracked, or null (a single-row read).</summary>
    Task<ChannelOutboundDelivery?> FindDeliveryAsync(Guid deliveryId, CancellationToken ct);

    /// <summary>The delivery, untracked; it must exist.</summary>
    Task<ChannelOutboundDelivery> GetDeliveryAsync(Guid deliveryId, CancellationToken ct);

    /// <summary>The queue rows captured by the delivery, untracked.</summary>
    Task<List<SessionQueuedMessage>> ListDeliveryMembersAsync(Guid deliveryId, CancellationToken ct);

    /// <summary>How many of the session's open direct-reply members are pending or have no watermark.</summary>
    Task<int> CountUncertainDirectMembersAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The distinct routes of the session's open, settled-watermark direct-reply members, by prompt then conversation,
    /// at most <see cref="ActionPageSize"/>.
    /// </summary>
    Task<List<ChannelReplyDirectRootRow>> ListDirectReplyRootsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The ids of the open members of one direct-reply route at watermark <paramref name="through"/>.</summary>
    Task<Guid[]> ListDirectReplyMemberIdsAsync(Guid sessionId, long? promptSequence, string? provider, string? conversationId,
        string? handle, long through, CancellationToken ct);

    /// <summary>
    /// Closes the members' direct tail at <paramref name="through"/> when a next prompt is known or the session is
    /// still Stopped or Failed at <paramref name="terminalGeneration"/> (set-based).
    /// </summary>
    Task CloseDirectReplyTailAsync(Guid[] memberIds, long through, long? next, Guid sessionId, DateTime? terminalGeneration,
        DateTime closedAt, CancellationToken ct);

    // ---- bundles and incidents ---------------------------------------------------------------------------------

    /// <summary>The task, tracked, or null (first row).</summary>
    Task<AgentTask?> FindTaskTrackedAsync(Guid taskId, CancellationToken ct);

    /// <summary>Whether a ChannelAttachmentsDropped incident on the session carries <paramref name="failureReason"/>.</summary>
    Task<bool> HasAttachmentsDroppedIncidentAsync(Guid sessionId, string failureReason, CancellationToken ct);

    /// <summary>The agent whose PersistentSessionId is <paramref name="sessionIdText"/> (first row).</summary>
    Task<Guid?> FindSessionOwnerAgentIdAsync(string sessionIdText, CancellationToken ct);

    /// <summary>The agent of the catalog row, when it has one (first row).</summary>
    Task<Guid?> FindChannelAgentIdAsync(string provider, string externalId, CancellationToken ct);
}

public sealed record ChannelReplyTurnWindowRow(long Sequence, string? Text, string Kind, bool? IsApiError);

public sealed record ChannelReplyCatalogRow(string? ReplyHandle);

public sealed record ChannelReplyEnvelopeRow(Guid Id, string? EnvelopeJson);

public sealed record ChannelReplyDirectRootRow(long? Prompt, long? Through, long? Pending, string? Provider,
    string? Conversation, string? Handle);
