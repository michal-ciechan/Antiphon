using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// The named, computable conditions that make a piece of work "stuck" (CARD-0035 §D1). Every member
/// is a predicate over stored state — nothing here is a heuristic reading of a screen, and nothing
/// is inferred from silence alone.
///
/// <para>The numbering is part of the contract: the client maps kind → label/colour/actions, so a
/// member is APPENDED, never renumbered.</para>
/// </summary>
public enum AttentionKind
{
    /// <summary>The delegate asked a question. Only a human answer moves this.</summary>
    BlockedQuestion = 0,

    /// <summary>
    /// A queued message is PARKED: still Pending, still visible, and no automatic path will ever type it again (CARD-0055).
    /// The headline is its <c>parkedText</c>: why, and what works now (CARD-2837).
    /// </summary>
    ParkedMessage = 1,

    /// <summary>An open task whose session row is missing, Stopped, Failed, or already ended.</summary>
    DeadSession = 2,

    /// <summary>Dispatched, past the grace, and the session has written not one transcript entry.</summary>
    NeverStarted = 3,

    /// <summary>
    /// The delegate reported, but the report carried no correlation marker, so the task could not be
    /// settled from it (<see cref="AgentIncidentKind.DelegateReportUncorrelated"/>).
    /// </summary>
    UncorrelatedReport = 4,

    /// <summary>
    /// Well past the caller's own estimate AND idle at the prompt — the "finished but never
    /// reported" shape. A session that is mid-turn is deliberately NOT a member: genuinely slow is
    /// not stuck, and a view that says otherwise is not worth opening.
    /// </summary>
    PastExpectedIdle = 5,

    /// <summary>The check budget ran out with the task still open — nobody is watching it any more.</summary>
    ChecksSpent = 6,

    /// <summary>
    /// The runner and the database disagree about a session: runner-Running against a DB row that
    /// says Failed or Stopped (Error — the row is wrong, and a wrong row silently disables check-ins
    /// to that session), or a runner session with no DB row at all (Warning — unclaimed is suspect,
    /// not proven broken, and it is usually somebody's live work). ABSENT rather than empty when
    /// <see cref="AttentionDto.RunnerConsulted"/> is false.
    /// </summary>
    SessionDisagreement = 7,

    /// <summary>
    /// Error-or-worse incidents in the recency window that no row above already carries, collapsed
    /// per agent and kind. Ungrouped this is the noisiest condition by an order of magnitude
    /// (measured 2026-08-17 on the live database: 107 raw rows, 4 grouped).
    /// </summary>
    RecentCriticalIncident = 8,

    /// <summary>Context, not an alarm: tasks that Failed inside the recency window.</summary>
    RecentFailure = 9,

    /// <summary>
    /// Closing on a deadline that will FAIL the task: the role's hard wall-clock ceiling, or — while
    /// the session is mid-turn — the phase-aware model-wait / local-execution deadline (CARD-0020
    /// S2/S3, <see cref="TaskDeadlinePolicy"/>). Surfaced from 80% of the limit, the way
    /// <c>NeverStartedGrace</c> previews the delivery watchdog, so the operator sees it while a
    /// human still has the option of a reply, a check or a cancel.
    ///
    /// <para>It sits BELOW <see cref="PastExpectedIdle"/> in the first-match order on purpose. That
    /// condition covers "past the estimate and NOT mid-turn" and explicitly declines the mid-turn
    /// case — a session that is working is "never listed for being slow, however far past the
    /// estimate it has run" — and the mid-turn case is exactly the hole this fills. An idle task
    /// keeps the more explanatory row; a working one falls through to this.</para>
    ///
    /// <para><b>Boot episode (CARD-1151).</b> A task whose accepted boot prompt has had no model
    /// reply gets this kind ABOVE PastExpectedIdle and ProgressStalled, and its row promises no
    /// outcome: no clock fails, stops or retries a boot episode. It is detection (Warning, from the
    /// 80% preview and at the boot deadline) and then an operator decision (Error, from the
    /// operator threshold): keep waiting, reply, or explicitly cancel or retry. Derived from the
    /// current boot facts, so a model reply removes it.</para>
    /// </summary>
    Overdue = 10,

    /// <summary>
    /// Dispatched, past the delivery grace, the brief's own queue row is still <c>Pending</c>, and
    /// the session is mid-turn (CARD-0117 S5). The delivery watchdog declined to fail-and-kill on
    /// that evidence (CARD-0055) and handed the bound to <c>TaskDeadlinePolicy</c>. Computed from
    /// live state — no new incident kind. Ordered below <see cref="NeverStarted"/> and above
    /// <see cref="UncorrelatedReport"/>.
    /// </summary>
    BriefUndelivered = 11,

    /// <summary>
    /// A working session whose transcript rows keep landing and none of them is new (CARD-0153,
    /// <c>TaskProgressPolicy</c>). Computed live from the same verdict the stall sweep raises on
    /// — the row exists because the condition holds now, not because it held once. Ordered after
    /// <see cref="PastExpectedIdle"/> (which declines the mid-turn case) and before
    /// <see cref="Overdue"/>. Detection only: Reply, Cancel, OpenDrawer; never a kill.
    /// </summary>
    ProgressStalled = 12,

    /// <summary>A card is parked until a human makes and records a decision.</summary>
    CardNeedsDecision = 13,

    /// <summary>
    /// A card that has sat In Progress with nobody on it past <c>CardTransitions:StaleAfterDays</c>
    /// (CARD-0040 §2.5): no open bound task, no live session, not owned by a card session. Computed
    /// at read time from rows that already exist — no storage, and no alert sink, because it is a
    /// state rather than an incident.
    ///
    /// <para>DETECTION ONLY, the CARD-0153 rule: nothing here moves the card, kills anything or
    /// dispatches anything. Warning, so it lands in the <c>suspect</c> group rather than demanding
    /// an answer now.</para>
    /// </summary>
    CardStalled = 14,

    /// <summary>
    /// A task that Failed before it was ever dispatched, whose caller has not yet heard (CARD-0231).
    /// Error, so it lands in the counted "Broken" group rather than the collapsed RecentFailure
    /// history. The reminder machinery's own state is the predicate: armed while
    /// <c>DispatchedAt == null &amp;&amp; NextCheckAt != null</c>, gone the moment anything
    /// acknowledges it. Not subject to RecentFailure's 24-hour window.
    /// </summary>
    FailureUnacknowledged = 15,

    /// <summary>
    /// An orchestrator session did a cold investigation run — consecutive source reads with no
    /// dispatch and no report naming those files (CARD-0247). Warning, Process group, after
    /// <see cref="FailureUnacknowledged"/>. Detection only: the row exists because the sweep
    /// wrote an <c>OrchestratorInvestigation</c> incident, and nothing here dispatches or kills.
    /// </summary>
    OrchestratorInvestigation = 16,

    /// <summary>
    /// An inbound channel message the Antiphon consumer group never consumed within the gateway's
    /// budget (CARD-0245 S2). Critical. The row has no required agent: the event can arrive before
    /// the restarted bridge has catalogued the channel. Detection only — never a restart.
    /// </summary>
    InboundUnconsumed = 17,

    /// <summary>
    /// A caller-session Delegation or Check note still Pending past the shared delivery grace
    /// (CARD-0267). The task may already be settled; a busy caller simply has not reached a
    /// WhenIdle delivery point. Detection only — the row does not retry, cancel, kill, or
    /// SendNow, because bypassing WhenIdle can type into a busy caller composer.
    /// </summary>
    CallerNoteUndelivered = 18,

    /// <summary>
    /// A current cardless interactive session has been Running past a two-minute grace, its
    /// owning agent has non-blank Details, and the session has no transcript and no UI-origin
    /// queued message (CARD-0287). The start left Details as standing metadata and never
    /// supplied a prompt. Detection only: this row does not type Details, queue a message, or
    /// auto-fix the start. Only the fresh interactive launch shape qualifies
    /// (<c>CreatedAt == StartedAt</c> and a non-null composed stamp); a resume or Herdr attach
    /// of an empty shell must not raise it.
    /// </summary>
    CardlessDetailsNoPrompt = 19,

    /// <summary>
    /// A live session is holding queued-but-unconverted input: its latest <c>QueueEnqueue</c>
    /// transcript row has no later conversion while the session reads idle (CARD-0292, projected
    /// from an open <c>AgentIncidentKind.QueuedInputNeverConverted</c> incident and re-verified at
    /// read time, so the row exists because the condition holds now). The usual cause is a
    /// blocking TUI modal that swallowed the input — every health signal reads healthy while a
    /// message sits eaten. Detection only: nothing is killed, typed, or Esc'd from here.
    /// </summary>
    QueuedInputStuck = 20,

    /// <summary>
    /// A standing agent outlived the work it was created for (CARD-0239). Two arms, one
    /// exclusion set: not AlwaysOn, not a pool delegate, not channel-bound, no open task
    /// (Queued included), and not a project-root worker on a board that still has cards.
    /// Arm 1 is a live Running session that is idle at the prompt with the newest transcript
    /// older than 8 h. Arm 2 is a leftover identity — Idle/Stopped/Failed/Disconnected, a
    /// worktree cwd or the sole agent on a same-named zero-card board, untouched for 2 days.
    /// Detection only: nothing here stops, kills, retires, or archives an agent. Zero
    /// transcript rows are not this kind (<see cref="CardlessDetailsNoPrompt"/> /
    /// <see cref="NeverStarted"/> own that shape). Idle auto-compaction can delay arm 1 by
    /// refreshing the transcript clock; it does not suppress it.
    /// </summary>
    AgentOutlivedTask = 21,

    /// <summary>
    /// A Dispatched or Working task whose transcript already carries this task's marked
    /// closing line, and whose newest TurnEnd is a report boundary (CARD-0288). The live
    /// observer missed the settle (server-down catch-up is the usual cause); the dispatcher
    /// re-hands on the next tick. Detection only: nothing here settles, retries, or kills.
    /// Kill is not the repair — <c>FailDeadSessionTasksAsync</c> tries settlement first.
    /// </summary>
    ReportUnsettled = 22,

    /// <summary>
    /// Dispatched or Working, the closing-line nudge was issued, the session is idle, and
    /// no report token for this task is in the transcript (CARD-0294). Detection only —
    /// not <see cref="ReportUnsettled"/> (that kind is "marker present, settlement missed").
    /// Once the sweep Blocks, <see cref="BlockedQuestion"/> takes over. Appended after
    /// shipped 22; do not renumber.
    /// </summary>
    UnmarkedWaiting = 23,

    /// <summary>
    /// A model family is paused (CARD-0022): AutoDetected usage-limit hold, or a later CARD-0309
    /// Manual hold. Projected from active <c>ModelAvailabilityHold</c> rows — recency is
    /// lifecycle, no ack. Appended after shipped 23; do not renumber.
    /// </summary>
    ModelAvailabilityHold = 24,

    /// <summary>
    /// A complexity chain (or later a multi-candidate pin) has no available candidate
    /// (CARD-0090). Grouped one Error row per exhausted list source. Recency is lifecycle:
    /// the row disappears when the last blocked task is resumed, rerouted or cancelled.
    /// Appended after shipped 24; do not renumber.
    /// </summary>
    RoutingExhausted = 25,

    /// <summary>
    /// A schedule's last fire skipped, refused, failed, or is stuck at Claimed (CARD-0057 S5).
    /// Warning. Cleared by the next good fire or by disabling. <c>SkippedLate</c> is a fire
    /// row, not this. Appended after shipped 25; do not renumber.
    /// </summary>
    ScheduleMisfired = 26,

    /// <summary>
    /// CARD-0312 S3: a session's boot prompt record has had no model reply. Detection only since
    /// CARD-1156: nothing stops, restarts, types into or latches on it. Neither projection below
    /// matches the prompt against the intended request, so neither row is a delivery verdict.
    ///
    /// <para><b>Standing boot row (CARD-1156).</b> For a taskless AlwaysOn session the row is
    /// projected from the session's current facts at read time: the age of the latest prompt
    /// record on its current launch against the boot due (Warning) and the operator threshold
    /// (Error), with no qualifying boot-model reply on that launch (as decided by
    /// <c>BootReplyWatch.HasModelReplySinceAsync</c>, which ignores Grok rules-turn responses).
    /// It renders with or without a saved <c>standingBoot:v1;</c> incident. It makes no claim
    /// about delivery: the latest prompt record may be a queued one, and the row labels it so.</para>
    ///
    /// <para><b>Legacy <c>bootSeq=</c> row (CARD-0312).</b> For a live session that no AlwaysOn
    /// agent points at and no open task owns, the row is projected from a <c>bootSeq=</c>
    /// <c>AgentIncidentKind.LivenessProbeFailed</c> incident (kind 10, reused rather than minting
    /// a 48th) created inside the recency window, re-verified at read time against no model row
    /// past that incident's prompt sequence, and carries that incident's severity and message.</para>
    /// Appended after shipped 26; do not renumber.
    /// </summary>
    LivenessProbeFailed = 27,

    /// <summary>
    /// An import-origin card from a non-operator author that nobody has rated, still in Backlog
    /// (CARD-0327). Warning, not a decision — <see cref="AttentionSummaryDto"/> is unchanged.
    /// Cleared by a human rating, a move out of Backlog, or archive. Appended after shipped 27;
    /// do not renumber. The plan named this 27 when <see cref="ScheduleMisfired"/> was last;
    /// <see cref="LivenessProbeFailed"/> already occupies 27.
    /// </summary>
    ImportedIssueNeedsReview = 28,

    /// <summary>
    /// A declared orchestrator is running in the checkout itself (or a nested/unapproved
    /// sibling) rather than a dedicated sibling workspace (CARD-0251). Warning, Process
    /// group, after <see cref="OrchestratorInvestigation"/>. Detection only — never a
    /// gate. Plan reserved 17; that number shipped as InboundUnconsumed.
    /// </summary>
    OrchestratorWorkspace = 29,

    /// <summary>
    /// A Delegation Capability was issued, rotated, or revoked (CARD-0398). Info on issue/rotate,
    /// Warning on revoke. Recency 24 h. Detection only — revoke is the withdrawal.
    /// Appended after shipped 29; do not renumber.
    /// </summary>
    DelegationCapability = 30,
    HerdrSupervisionHeld = 31,
    StandingContinuityDecision = 34,

    /// <summary>
    /// CARD-0412: a capacity-recovery episode exhausted its three admitted attempts. Error,
    /// grouped as broken. Derived from the durable wait so incident pruning cannot hide it.
    /// Appended after shipped 31; do not renumber.
    /// </summary>
    CapacityRecoveryExhausted = 32,
    /// <summary>Durable logical Check service outage, fallback use or declared standby readiness defect.</summary>
    StandingSpecialistHealth = 33,
    LandHeld = 35,
    LandNoProgress = 36,
    LandOutcomeUnconfirmed = 37,
    LandLegacyUnverified = 38,
    /// <summary>
    /// CARD-0508: an unconfirmed dispatch-base warning (pending intent or DispatchBase note).
    /// Appended after shipped 38; do not renumber.
    /// </summary>
    DispatchWarningUnconfirmed = 40,

    /// <summary>
    /// CARD-0514: an open remote-control management menu is blocking input. Process group,
    /// OpenAgent/OpenDrawer. Visible independently of incident pruning.
    /// </summary>
    RemoteControlModal = 39,

    /// <summary>
    /// CARD-0547: an open task holds an unresolved commit-recovery obligation older than two
    /// minutes — settlement made a gated commit but could not save its record, and the sweeps are
    /// holding the task for the re-hand. Appended after shipped 40; do not renumber.
    /// </summary>
    CommitRecoveryPending = 41,

    /// <summary>
    /// CARD-0535: a Queued non-specialist task has waited on a dispatcher hold past
    /// <c>Delegation:DispatchHeldWarningSeconds</c>. ConditionKey <c>dispatch-held:{id:N}</c>.
    /// Dated routing pins are excluded. Appended; never renumber.
    /// </summary>
    DispatchHeld = 42,

    /// <summary>
    /// CARD-0079: an AlwaysOn Claude Check seat has a silent explicit auto-compaction
    /// continuation. Warning while the episode is open, Error when it needs a decision.
    /// Cleared only by receipt-backed recovery or operator supersession. Appended; never renumber.
    /// </summary>
    CompactionContinuationStalled = 43,

    /// <summary>A live pool delegate has no open task past twice the release grace. Error.</summary>
    PoolDelegateUnreleased = 44,

    /// <summary>A stop or deferred remote kill has remained unresolved for five minutes. Error.</summary>
    SessionStopStuck = 45,

    /// <summary>A live session older than ten minutes has no agent pointer, card or open task. Warning.</summary>
    SessionUnowned = 46,

    /// <summary>Grouped candidates from the last successful local OS census. Warning; absent before a run.</summary>
    ZombieCensusReport = 47,

    /// <summary>
    /// A task still open under a card that has been closed or archived (CARD-0738). Not stopped
    /// by design: a human cancels it or reopens the card. Appended after shipped 47; do not renumber.
    /// </summary>
    CardClosedWhileWorking = 48,

    /// <summary>A delegate explicitly reported it cannot read its delivered task input.</summary>
    TaskInputUnreadable = 52,

    /// <summary>A phone-home runner remains ineligible past the outage grace. Error.</summary>
    RunnerUnavailable = 49,

    /// <summary>A stale child-journal record fences repository mutation. Error.</summary>
    RepositoryChildJournalStale = 50,

    /// <summary>An outbound agent reply is held, failed or has uncertain broker acceptance.</summary>
    ChannelOutboundDelivery = 51,

    /// <summary>CARD-0826: latest complete or incomplete daily host cleanup receipt.</summary>
    HostCleanupSummary = 53,

    /// <summary>CARD-0826: fresh host or runner storage pressure observation.</summary>
    HostCleanupDiskPressure = 54,

    /// <summary>CARD-0826: an expired hold still requires explicit disposition.</summary>
    HostCleanupHoldExpired = 55,

    /// <summary>CARD-0826: eligible inventory-only worktrees sustained over complete daily reports.</summary>
    WorktreeCleanupBacklog = 56,

    /// <summary>
    /// A phone-home seat that occupies capacity while its task is not Dispatched or Working.
    /// Warning at <c>Attention:SeatIdleWarningMinutes</c> (30), Error at
    /// <c>Attention:SeatIdleErrorMinutes</c> (180). Key <c>seat-idle:{runnerId}:{sessionId:N}</c>.
    /// The local host is out of scope (D-4). Detection only.
    /// </summary>
    SeatIdle = 57,

    /// <summary>
    /// Phone-home <c>inFlight</c> minus Dispatched/Working, when at least one idle seat is
    /// behind that gap, on the same warning and error ages. Key <c>occupancy-divergence:{hostId}</c>.
    /// The local host is samples only (D-4). Detection only.
    /// </summary>
    OccupancyDivergence = 58,

    /// <summary>
    /// An occupying phone-home slot with <c>orphan=true</c>. Warning immediately.
    /// Key <c>slot-orphan:{runnerId}:{sessionId:N}</c>. Exited slots and the local host are
    /// out of scope (D-4, D-6). Detection only.
    /// </summary>
    SlotOrphan = 59,
    ProviderInputWait = 60,

    /// <summary>
    /// Never-typed notes on one running destination have a withhold record older than
    /// <c>DeliveryVerification.PendingNoteAlertAgeSeconds</c>, and at least
    /// <c>DeliveryVerification.PendingNoteAlertMinimumCount</c> of them. One Warning row
    /// per session. Stopped and failed sessions are omitted. Detection only: the projection
    /// does not flush or send.
    /// </summary>
    PendingNotesAged = 61,

    /// <summary>
    /// CARD-1610: a pooled Working session with no open task is past the pool idle TTL.
    /// Warning. Detection only — nothing is killed or released. Key
    /// <c>pooled-working:{sessionId:N}:{generation}</c>.
    /// </summary>
    PooledSessionWorkingPastTtl = 62,

    /// <summary>
    /// CARD-1610: a Failed task whose session is still running, or whose release is not
    /// confirmed. Warning. Suppresses the duplicate seat-idle and slot-orphan rows for that
    /// session. Detection only — nothing is stopped, retried, or released.
    /// </summary>
    FailedTaskSessionHeld = 63,
    CeilingHold = 64,

    /// <summary>
    /// CARD-1677 S3: an allow-listed Linux runner's worktree volume (<c>WorkspaceDiskAlarm:Runners</c>,
    /// <c>server2 -&gt; /work</c>) is at or above <c>WorkspaceDiskAlarm:UsedPercent</c> (85) used in a
    /// fresh host-stats sample. Warning. Report only: nothing is deleted. Key
    /// <c>workspace-disk-low:{runnerId}</c>.
    /// </summary>
    WorkspaceDiskLow = 65,

    /// <summary>CARD-2119: an allow-listed physical host has an open sustained iowait episode.</summary>
    HostIoWaitSustained = 66,

    /// <summary>CARD-2441. A successful Review's current Clean finding has no reviewed commit.</summary>
    ReviewEvidenceUnbound = 69,

    /// <summary>
    /// CARD-2436 D-3: an operator reset force-retired a runner in the last 24 hours (one row per
    /// <c>RunnerForceRetired</c> incident). Warning. The row names the requester, the reason and each killed
    /// session with its age and <c>server=known</c> or <c>server=absent</c>.
    /// </summary>
    OperatorRunnerReset = 67,

    /// <summary>Open quarantined directories exceed this runner's limit for new workspace leases.</summary>
    WorkspaceSlotPoolDegraded = 68,
    /// <summary>Runner observation of a delayed workspace slot transition. Warning only.</summary>
    WorkspaceSlotTransitionStuck = 70,
    /// <summary>A publication proposal, hold or unconfirmed handoff. Only opens the card.</summary>
    CardPublicationReview = 71,
    BlockedRunnerSync = 72,
    BlockedReportCompleted = 73,
    BlockedAged = 74,
    StandingAgentUnavailable = 75,

    /// <summary>
    /// CARD-2711: a main repository the server maintains has an objects/maintenance.lock older than a day, or more
    /// loose objects, packs or loose refs than the RepositoryGitMaintenance limits after the last nightly pass.
    /// Warning. The headline says what to do; nothing deletes the lock. Key <c>repository-git-maintenance:{repo}</c>.
    /// </summary>
    RepositoryMaintenanceNeeded = 76,

    /// <summary>
    /// CARD-0271: the latest finished CI push run on master failed, timed out or failed to start. Error. One row
    /// for the repository; a later green run clears it. Read only: nothing is rerun or written to GitHub. Key
    /// <c>master-ci:{repository}:{workflowId}:master</c>.
    /// </summary>
    MasterCiFailed = 77,

    /// <summary>
    /// CARD-2879: GitHub refuses to close or reopen the issue of a card (401, 403, 404, 410 or 422; never an outage or a rate
    /// limit), so card and issue differ. Warning. One row for each card; it goes when both agree, and while the card is
    /// archived or the tracker is off. Every bidirectional sync tries again. Key <c>tracker-push-refused:{cardId:D}</c>.
    /// </summary>
    TrackerPushRefused = 78,
}

public sealed record CardPublicationDto(Guid BoardId, Guid CardId, string Identifier, CardStatus Status,
    string Disposition, string Reason, IReadOnlyList<CardPublicationOperationDto> Operations);

public sealed record CardPublicationOperationDto(Guid TaskId, AgentTaskRole Role, Guid OperationId,
    string SourceSha, string VerifiedSha, DateTime ConfirmedAt, LandCleanupStatus Cleanup, Guid? ReviewEvidenceId);

/// <summary>
/// Which of the verbs the server already serves apply to a row (CARD-0035 §D3). No new server verbs
/// exist for this view — the list names existing endpoints so the client never has to infer them
/// from the kind.
/// </summary>
public enum AttentionAction
{
    /// <summary>Answer a blocked delegate in place — <c>POST /api/agent-tasks/{id}/reply</c>.</summary>
    Reply = 0,

    /// <summary><c>POST /api/agent-tasks/{id}/retry</c>.</summary>
    Retry = 1,

    /// <summary><c>POST /api/agent-tasks/{id}/cancel</c>.</summary>
    Cancel = 2,

    /// <summary><c>POST /api/agent-tasks/{id}/escalate</c>.</summary>
    Escalate = 3,

    /// <summary><c>POST /api/sessions/{id}/messages/{messageId}/send-now</c> — bypasses parking.</summary>
    SendNow = 4,

    /// <summary><c>DELETE /api/sessions/{id}/messages/{messageId}</c>.</summary>
    CancelMessage = 5,

    /// <summary>Read the check digest before deciding — the right answer is often "leave it".</summary>
    OpenDrawer = 6,

    /// <summary><c>POST /api/sessions/{id}/kill</c>. Slice 2's disagreement rows only.</summary>
    KillSession = 7,

    /// <summary>Open the agent's incident drawer.</summary>
    OpenAgent = 8,

    /// <summary>Open the card that is waiting on a decision.</summary>
    OpenCard = 9,

    /// <summary>
    /// CARD-0309: <c>DELETE /api/model-availability/{kind}/{alias}</c>. Only on
    /// <see cref="AttentionKind.ModelAvailabilityHold"/> rows that carry kind+alias.
    /// </summary>
    ClearHold = 10,

    /// <summary>
    /// CARD-0294 S1: replay the task's standing authority as the answer —
    /// <c>POST /api/agent-tasks/{id}/continue</c>. Appended after shipped 10; do not renumber.
    /// </summary>
    Continue = 11,

    /// <summary>Operator-only POST /api/sessions/{id}/messages/{messageId}/abandon. Never resends.</summary>
    AbandonMessage = 12,

    /// <summary>CARD-2879: <c>POST /api/boards/{boardId}/tracker/sync</c>, which pushes the card's state once more.</summary>
    PushAgain = 13,
}

/// <summary>
/// One thing that needs a human, and enough of the why to decide without opening anything.
/// </summary>
/// <param name="Severity">
/// Critical = needs you now, Error = broken, Warning = suspect. The client groups on this, so it is
/// the row's rank as well as its colour.
/// </param>
/// <param name="Headline">One server-computed line naming the condition in the row's own numbers.</param>
/// <param name="Evidence">
/// The derivation, in text: the incident message, the failure reason, the parked body, and — for a
/// task that has been checked — the tail of its latest check digest.
/// </param>
/// <param name="SinceUtc">When the condition began, best-effort. Ordering key within a severity.</param>
/// <param name="SubtreeCostUsd">
/// Rolled-up spend for the task and everything under it. On the row rather than buried in a report:
/// what a stuck delegate has already cost is half the decision about what to do with it.
/// </param>
public sealed record AttentionItemDto(
    AttentionKind Kind,
    AlertSeverity Severity,
    Guid? TaskId,
    Guid? SessionId,
    Guid? AgentId,
    Guid? MessageId,
    string Title,
    string Headline,
    string Evidence,
    DateTime? SinceUtc,
    decimal? SubtreeCostUsd,
    IReadOnlyList<AttentionAction> Actions,
    Guid? CardId = null,
    Guid? BoardId = null,
    string? ModelKind = null,
    string? ModelAlias = null,
    string? ConditionKey = null,
    Guid? LandRequestId = null,
    Guid? LandNotificationId = null,
    Guid? HoldingTaskId = null,
    // CARD-0672 D-3: a DispatchHeld row's dominant hold class (lease, remoteprep, runner, cap, ...).
    string? HoldClass = null,
    // CARD-0691: the whole candidate class from the same snapshot as the five-example preview.
    IReadOnlyList<ZombieCensusRow>? CensusCandidates = null,
    Guid? HostCleanupRunId = null,
    string? HostCleanupOwner = null,
    string? HostCleanupRefusal = null,
    DateTime? HostCleanupHoldExpiryUtc = null);

/// <param name="RunnerConsulted">
/// Whether this sweep used a fresh session list from the background poll. False means the runner-derived condition
/// (<see cref="AttentionKind.SessionDisagreement"/>) is ABSENT rather than empty — the difference
/// between "nothing disagrees" and "nobody asked", which the client must not collapse.
/// </param>
public sealed record AttentionDto(
    DateTime GeneratedAt,
    bool RunnerConsulted,
    IReadOnlyList<AttentionItemDto> Items,
    // CARD-1085: unfiltered census. A minSeverity read still reports every kind that was built.
    IReadOnlyList<AttentionKindCountDto>? KindCounts = null,
    bool ParkedMessagesTruncated = false,
    int ParkedMessagesNextSkip = 0);

/// <summary>How many rows of one kind the sweep built, before a severity floor hid any.</summary>
public sealed record AttentionKindCountDto(AttentionKind Kind, int Count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CriticalCount = null);

/// <summary>Counts for the global navigation badge, without returning the attention rows.</summary>
public sealed record AttentionSummaryDto(
    int Open,
    int Decisions,
    DateTime GeneratedAt)
{
    public static AttentionSummaryDto From(AttentionDto attention) => new(
        attention.KindCounts?.Where(item => item.Kind != AttentionKind.RecentFailure && item.Kind != AttentionKind.LandLegacyUnverified)
            .Sum(item => item.Count)
            ?? attention.Items.Count(item => item.Kind != AttentionKind.RecentFailure && item.Kind != AttentionKind.LandLegacyUnverified),
        attention.KindCounts?.Where(item => item.Kind == AttentionKind.CardNeedsDecision).Sum(item => item.Count)
            ?? attention.Items.Count(item => item.Kind == AttentionKind.CardNeedsDecision),
        attention.GeneratedAt);
}
