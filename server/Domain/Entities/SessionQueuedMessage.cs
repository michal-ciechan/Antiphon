using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// A message the user has lined up to send to an agent session. "Send now" messages are delivered
/// immediately and never stored; only "wait until idle" messages live here as <see cref="QueuedMessageStatus.Pending"/>
/// rows until the agent reaches a turn-end (then the oldest pending message is delivered, one per turn).
/// Persisted so a queued message survives a server restart and reattaches to the live session.
/// </summary>
public class SessionQueuedMessage
{
    // Direct transport retains its original route and accepted text frontier across restart.
    // A pending frontier is an in-flight/uncertain publication, never permission to replay.
    public long? DirectReplyPromptSequence { get; set; }
    public long? DirectReplyThroughSequence { get; set; }
    public long? DirectReplyPendingThroughSequence { get; set; }
    public string? DirectReplyProvider { get; set; }
    public string? DirectReplyConversationId { get; set; }
    public string? DirectReplyHandle { get; set; }
    public DateTime? DirectReplyTailClosedAt { get; set; }
    public Guid? ReviewThreadId { get; set; }
    public DateTime? ReviewReplyConsumedAt { get; set; }
    public string? RuntimeActionKey { get; set; }
    /// <summary>Versioned full-inline capability; survives retries and reloads. Null is ordinary delivery.</summary>
    public string? SpecialistInputPolicyJson { get; set; }
    /// <summary>Deadline/identity of an optional specialist brief, never a completion note.</summary>
    public DateTime? ExecutionDeadlineAt { get; set; }
    public Guid? ExecutionTaskId { get; set; }
    public string? PinRefreshKey { get; set; }
    public int? PinRequestedRevision { get; set; }
    public string? PinRequestedHash { get; set; }
    public int? PinRequestedLocationGeneration { get; set; }
    public string? RulesRefreshKey { get; set; }
    public string? RulesReceiptJson { get; set; }
    public DateTime? RulesDeadlineAt { get; set; }
    public DateTime? RulesAcknowledgedAt { get; set; }
    public string? RulesFailure { get; set; }
    public long? RulesPromptSequence { get; set; }
    public long? RulesTurnEndSequence { get; set; }
    public Guid? RulesCoveredByMessageId { get; set; }
    public Guid? RulesChainId { get; set; }
    public int RulesFollowOnCount { get; set; }
    public long? RulesBoundarySequence { get; set; }
    /// <summary>
    /// CARD-2694: on a relaunch continue row, the transcript sequence of the interrupted turn's opening
    /// prompt. The turn this row opens owns that prompt's channel rows. Null on every other row.
    /// </summary>
    public long? ResumesPromptSequence { get; set; }
    public Guid Id { get; set; }
    /// <summary>Native inbound that owns this durable Channel prompt, unique across queue rows.</summary>
    public Guid? SourceChannelInboundId { get; set; }
    /// <summary>The outbound intent that owns publication of this reply, until terminal settlement.</summary>
    public Guid? ChannelOutboundDeliveryId { get; set; }
    /// <summary>Complete historical window classified as ineligible; not publication or settlement.</summary>
    public DateTime? ChannelReplyDiscoveryClosedAt { get; set; }
    public Guid AgentSessionId { get; set; }

    /// <summary>The text delivered into the agent's terminal (a carriage return is appended on send).</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>The remote file bytes owned by this queue identity, retained through delivery retries.</summary>
    public string? RemoteSpillBody { get; set; }

    /// <summary>The runner-relative file named by <see cref="Id"/> in the queued pointer.</summary>
    public string? RemoteSpillRelativePath { get; set; }

    public QueuedMessageStatus Status { get; set; } = QueuedMessageStatus.Pending;

    /// <summary>FIFO ordering key — monotonic per session in enqueue order.</summary>
    public long Sequence { get; set; }

    /// <summary>Who enqueued it (drives batching: only Channel messages coalesce).</summary>
    public QueuedMessageOrigin Origin { get; set; } = QueuedMessageOrigin.Ui;

    /// <summary>
    /// For Channel-origin messages: <c>"{provider}:{conversationId}"</c> — the batching key
    /// (only a contiguous run of the SAME conversation coalesces into one delivery).
    /// </summary>
    public string? ConversationKey { get; set; }

    /// <summary>The delegated task a completion note reports, when this is a delegation completion row.</summary>
    public Guid? SourceTaskId { get; set; }
    public Guid? SourceLandNotificationId { get; set; }
    /// <summary>Independent hold/failure/triage purpose; never a task completion stamp.</summary>
    public Guid? SourceTaskSupervisionNoticeId { get; set; }

    /// <summary>
    /// The schedule that enqueued this row (CARD-0057). Used to cancel a previous still-Pending
    /// copy so a recurring prompt that missed several days delivers once on boot, not N times.
    /// </summary>
    public Guid? SourceScheduleId { get; set; }

    /// <summary>The normalized digest of a completion report, or the immutable normalized body of a Mention occurrence.</summary>
    public string? ContentDigest { get; set; }

    /// <summary>The exact non-report prefix of a completion note.</summary>
    public string? NoteHeader { get; set; }

    /// <summary>
    /// CARD-0330: a completion note the output distiller is still improving. The flush skips a
    /// Pending row whose hold is in the future; SendNow ignores it; a hold in the past is not a hold.
    /// </summary>
    public DateTime? HoldUntil { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime? CanceledAt { get; set; }

    /// <summary>
    /// Typed attempts plus failed Enter-only recoveries (CARD-0055 / CARD-0501). Survives the revert
    /// a failed verification does — that is the point: it is what stops an automatic retry looping
    /// forever, and at <c>MaxDeliveryAttempts</c> the message parks for a human instead.
    /// A Claude withhold does not increment this. See <see cref="WithholdCount"/>.
    /// </summary>
    public int DeliveryAttempts { get; set; }

    /// <summary>
    /// CARD-1591. How many durable Claude withhold cycles were recorded while this note was still
    /// untyped. The first observation and each later observation with a different reason count
    /// once. A repeat of the same reason does not increment it. Expiry, standing recovery,
    /// resume receipt, late-confirm, land receipt, and the absent-launch hold do not read this
    /// field as a delivery attempt.
    /// </summary>
    public int WithholdCount { get; set; }

    /// <summary>When the durable withhold was first recorded. Kept across later cycles. Null when <see cref="WithholdCount"/> is 0.</summary>
    public DateTime? FirstWithheldAt { get; set; }

    /// <summary>
    /// When the latest withhold cycle was recorded. Equals <see cref="FirstWithheldAt"/> on the
    /// first cycle and moves once when a later cycle has a different reason. Null when
    /// <see cref="WithholdCount"/> is 0.
    /// </summary>
    public DateTime? LastWithheldAt { get; set; }

    /// <summary>Queue reason stored with the withhold record. Not a delivery verdict.</summary>
    public string? LastWithholdReason { get; set; }

    /// <summary>When the most recent attempt started typing.</summary>
    public DateTime? LastDeliveryStartedAt { get; set; }

    /// <summary>
    /// Accepted generation of the last delivery attempt or, for a never-typed caller note,
    /// the generation that collected its page. A generation alone proves no submission.
    /// </summary>
    public DateTime? LastDeliveryGeneration { get; set; }

    /// <summary>CARD-0412: keyed recovery action that selected this row. Unique when non-null.</summary>
    public string? CapacityRecoveryActionKey { get; set; }

    public Guid? CapacityWaitId { get; set; }
    public int? CapacityWaitVersion { get; set; }

    /// <summary>
    /// Durable outcome of the most recent attempt (CARD-0340 S3 / CARD-0342). Cleared when a
    /// fresh body is stamped <see cref="QueuedMessageStatus.Sent"/>; persisted before every
    /// revert or park. Null on a <c>Sent</c> row means the process did not live to judge.
    /// </summary>
    public DeliveryVerdict? DeliveryVerdict { get; set; }

    /// <summary>When <see cref="DeliveryVerdict"/> was recorded.</summary>
    public DateTime? DeliveryVerdictAt { get; set; }

    /// <summary>
    /// The transcript <c>Sequence</c> floor captured just before the most recent attempt typed —
    /// null when the session had no transcript to observe. The anti-duplicate keystone: before any
    /// path re-types a previously attempted message it re-runs the prompt matcher over
    /// <c>UserPrompt</c> rows past this sequence, and a match marks the message Sent with zero
    /// writes to the terminal. Automatic retry is safe only because the retry looks before it types.
    /// </summary>
    public long? LastDeliveryBaselineSequence { get; set; }

    /// <summary>
    /// Outcome marker for the channel-facing reply this row caused, not publication ownership.
    ///
    /// <para>On <see cref="QueuedMessageOrigin.Channel"/> rows (CARD-0067): when the reply this
    /// message OWES its human was settled — either a <c>ChannelReply</c> was produced for it, or
    /// it was abandoned unanswered (which raises a Critical
    /// <see cref="Domain.Enums.AgentIncidentKind.ChannelReplyLost"/> incident). Null on a Sent
    /// channel row means "somebody in a chat is still waiting". Open-correlation queries filter
    /// <c>Origin == Channel</c>, so this is the Channel-row settlement bit.</para>
    ///
    /// <para>With CARD-0519 unified recovery enabled, <see cref="ChannelOutboundDeliveryId"/>
    /// owns catalog-backed main and eligible machine replies before preparation. This timestamp commits with
    /// producer acceptance, intentional suppression or durable terminal loss; capture, Held and
    /// PublishUncertain leave it null. Trailing fragments never settle their root's sources again.
    /// The disabled or catalog-less direct path retains claim-before-produce and exception reopening, including
    /// the CARD-0250 machine attachment follow-up. Machine rows remain outside Channel-origin
    /// open-correlation queries.</para>
    ///
    /// <para>CARD-0067. This column is the durable half of the round trip. The message coming IN
    /// was always in Postgres; the route back OUT lived in a <c>ConcurrentDictionary</c> inside
    /// <c>ChannelReplyDispatcher</c>, so a server restart between "routed" and "turn ended" voided
    /// the reply with no log line, no incident and no user-visible signal. On 2026-08-17 a restart
    /// at 09:05:01Z killed four live correlations and a family's guest list was emitted twice and
    /// published never. The reply target is now resolved from this row at dispatch time
    /// (<see cref="ConversationKey"/> carries <c>{provider}:{conversationId}</c>), and this
    /// timestamp is what keeps a restart from ANSWERING THE SAME TURN TWICE into a live chat.</para>
    /// </summary>
    public DateTime? ChannelReplySettledAt { get; set; }

    /// <summary>
    /// CARD-0514: automatic remote-control arm discriminator. Ordinary rows stay
    /// <see cref="RemoteControlMaintenanceKind.None"/>. The row <see cref="Id"/> is the request identity.
    /// </summary>
    public RemoteControlMaintenanceKind MaintenanceKind { get; set; }

    /// <summary>Accepted generation this automatic arm is bound to. Null on ordinary rows.</summary>
    public DateTime? MaintenanceAcceptedStartedAt { get; set; }

    public RemoteControlArmResult? MaintenanceResult { get; set; }
    public DateTime? MaintenanceResultAt { get; set; }

    /// <summary>Short typed evidence (no screens, bodies, URLs, credentials).</summary>
    public string? MaintenanceEvidence { get; set; }

    /// <summary>Committed before the first possible automatic-arm write.</summary>
    public DateTime? SubmissionStartedAt { get; set; }

    /// <summary>
    /// True while this automatic arm occupies the per-generation unique slot.
    /// Cleared on a terminal result so a generation-level veto can survive without blocking history.
    /// </summary>
    public bool MaintenanceSlotActive { get; set; }

    /// <summary>
    /// CARD-0514 D-7: original direct-card work deferred while a modal is open.
    /// Null on ordinary rows. Combined with <see cref="MaintenanceAcceptedStartedAt"/> this is W.
    /// </summary>
    public Guid? DeferredFromRunAttemptId { get; set; }

    public AgentSession AgentSession { get; set; } = null!;
}
