using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record AmbiguousSlotRelease(Guid TaskId, string RunnerId, string SlotId, int? Generation, int Attempt);

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>AttentionService</c>'s ChannelOutbound, Supervision,
/// Leaks, Seats and TaskInputs partials, on the service's own context. Every read keeps the query, order and Take it
/// had in the partial; the projections that were anonymous types are the row records below, still projected in SQL.
/// The main <c>AttentionService.cs</c> feed reads are on this same port: each query keeps the filter, the
/// projection, the join and the correlated subquery it had, and the nested stores are the ones the feed
/// constructed over its context.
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

    /// <summary>
    /// Untold late reports, and Pending notices of any purpose whose typed pointer proves nothing (CARD-2871), whose
    /// work no later successful task on the same card replaced, by creation then id.
    /// </summary>
    Task<List<TaskSupervisionNotice>> ListOpenSupervisionNoticesAsync(CancellationToken ct);

    // Leaks

    Task<List<AmbiguousSlotRelease>> ListAmbiguousSlotReleasesAsync(CancellationToken ct);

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

    /// <summary>Working beyond the TTL or held for unpublished work.</summary>
    Task<List<AgentIncident>> ListPoolHoldIncidentsAsync(CancellationToken ct);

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

    // Feed (AttentionService.cs). Nested stores are the ones the feed constructed over its own context.

    ICommitRecoveryObligationsStore CommitRecovery { get => throw new NotSupportedException(); }

    ITaskDeadlineStore TaskDeadlines { get => throw new NotSupportedException(); }

    ICeilingHoldFactsStore CeilingHolds { get => throw new NotSupportedException(); }

    ITaskProgressStore TaskProgress { get => throw new NotSupportedException(); }

    IProviderSignInIncidentStore ProviderSignIn { get => throw new NotSupportedException(); }

    IQueuedInputWatchdogStore QueuedInput { get => throw new NotSupportedException(); }

    IStandingBootAttentionStore StandingBoot { get => throw new NotSupportedException(); }

    IBootReplyStore BootReplies { get => throw new NotSupportedException(); }

    /// <summary>Dispatched or Working tasks.</summary>
    Task<List<AgentTask>> ListOpenAttentionTasksAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Blocked tasks that are not specialist roles.</summary>
    Task<List<AgentTask>> ListBlockedNonSpecialistTasksAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Failed before dispatch, with the reminder still armed.</summary>
    Task<List<AgentTask>> ListUnacknowledgedFailuresAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The newest <paramref name="cap"/> failures completed since <paramref name="since"/>, excluding the unacknowledged arm.</summary>
    Task<List<AgentTask>> ListRecentFailuresAsync(DateTime since, int cap, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Chronological block, requeue and sync warning evidence for <paramref name="ids"/>.</summary>
    Task<List<AttentionBlockEventRow>> ListBlockEventsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Open Merge children of <paramref name="ids"/>.</summary>
    Task<List<AttentionMergeChildRow>> ListOpenMergeChildrenAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The newest quota-hold alias sourced from <paramref name="taskId"/>, or null.</summary>
    Task<string?> FindLatestQuotaAliasAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The given cards, keyed by card.</summary>
    Task<Dictionary<Guid, Card>> LoadCardsByIdAsync(List<Guid> cardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Uncleared pins that have not expired at <paramref name="now"/>.</summary>
    Task<List<RoutingPin>> ListLiveRoutingPinsAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Uncleared chain cells of <paramref name="complexities"/> that have not expired at <paramref name="now"/>.</summary>
    Task<List<AttentionComplexityCellRow>> ListLiveComplexityCellsAsync(List<TaskComplexity> complexities, DateTime now, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Move or Reopen revisions into NeedsDecision whose card is still there and not archived.</summary>
    Task<List<CardRevision>> ListNeedsDecisionMovesAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Bound work and its evidence for Attention, or Review alone on one board.</summary>
    Task<CardPublicationFacts> ReadCardPublicationsAsync(Guid? boardId, string[] automatedActors, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>Unrated non-operator imports still Auto and in Backlog.</summary>
    Task<List<ExternalIssueRef>> ListImportedIssueReviewsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>
    /// CARD-2879: links whose last state push was refused and whose card and issue still differ, with card and column.
    /// Not of an archived card, nor of a board whose tracker is off.
    /// </summary>
    Task<List<ExternalIssueRef>> ListRefusedPushesAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>In Progress cards with no owner session, no open non-specialist task and no live card session.</summary>
    Task<List<AttentionStalledCardRow>> ListStalledCardCandidatesAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Move or Reopen revisions into In Progress for <paramref name="cardIds"/>.</summary>
    Task<List<AttentionCardEnteredRow>> ListInProgressEntriesAsync(List<Guid> cardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Non-specialist tasks bound to <paramref name="cardIds"/>.</summary>
    Task<List<AttentionCardLastTaskRow>> ListCardStallTasksAsync(List<Guid> cardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The given sessions, projected to the liveness snapshot.</summary>
    Task<List<AttentionOpenSessionRow>> ListOpenTaskSessionsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Distinct sessions among <paramref name="sessionIds"/> that have any transcript row.</summary>
    Task<List<Guid>> ListSessionsWithAnyTranscriptAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>DelegateReportUncorrelated incidents of <paramref name="sessionIds"/>.</summary>
    Task<List<AttentionUncorrelatedReportRow>> ListUncorrelatedReportsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Delegation queue rows of <paramref name="sessionIds"/>.</summary>
    Task<List<AttentionDelegationBriefRow>> ListDelegationBriefsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Done, Canceled or archived cards among <paramref name="openCardIds"/>, keyed by card.</summary>
    Task<Dictionary<Guid, AttentionClosedCardRow>> LoadClosedCardsAsync(List<Guid> openCardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>TurnEnd rows of <paramref name="sessionIds"/>.</summary>
    Task<List<AttentionTurnEndRow>> ListTurnEndsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Assistant rows of <paramref name="sessionIds"/> whose text contains a report token.</summary>
    Task<List<AttentionReportTextRow>> ListReportTextsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Queued tasks.</summary>
    Task<List<AgentTask>> ListQueuedTasksAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Admission retries of <paramref name="ids"/> that recorded a terminal reason.</summary>
    Task<List<AgentTaskAdmissionRetry>> ListAdmissionFaultsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Held, HeldAged and Dispatched events of <paramref name="holdIds"/>.</summary>
    Task<List<AttentionHoldEventRow>> ListHoldEventsAsync(List<Guid> holdIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Pending land requests.</summary>
    Task<List<AttentionLandTask<AgentTaskLandRequest>>> ListPendingLandRequestsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Dispatch-warning intents not yet materialized, with a reply target.</summary>
    Task<List<AttentionLandTask<AgentTaskDispatchWarningIntent>>> ListPendingDispatchWarningIntentsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Open non-legacy notes with their task and optional queue evidence.</summary>
    Task<List<AttentionLandNote>> ListUnconfirmedLandNotesAsync(int evidenceChars, int landHeaderChars, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Count and newest events per task, with refusals grouped separately from receipts.</summary>
    Task<List<AttentionHistoricalLandGroup>> ListHistoricalLandGroupsAsync(
        AgentTaskEventType[] types, int visibleLines, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The parked, unconfirmed and abandoned-rules page and counts per eligible session.</summary>
    Task<AttentionParkedPage> ListParkedMessagesAsync(int maxAttempts, int skip, int limit, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Distinct agents that own a channel.</summary>
    Task<List<Guid>> ListChannelBoundAgentIdsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>CARD-2693: withheld, or never-attempted on an idle Running session, Pending notes past <paramref name="cutoff"/>.</summary>
    Task<List<PendingNotesAgedRow>> ListAgedPendingNotesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Owed caller reports past <paramref name="cutoff"/>, grouped by parent session.</summary>
    Task<List<AttentionOwedReportGroup>> ListOwedReportGroupsAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Pending Delegation or Check notes created before <paramref name="cutoff"/> with no land notification.</summary>
    Task<List<AttentionCallerNoteRow>> ListPendingCallerNotesAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The given tasks, projected to the caller-note check.</summary>
    Task<Dictionary<Guid, AttentionCallerNoteTaskRow>> LoadCallerNoteTasksAsync(List<Guid> taskIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Running cardless sessions started before <paramref name="cutoff"/> whose created and started stamps match and that have a composition.</summary>
    Task<List<AttentionCardlessSessionRow>> ListCardlessRunningSessionsAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Agents whose persistent pointer is one of <paramref name="keys"/>.</summary>
    Task<List<AttentionStandingDetailsRow>> ListStandingAgentsBySessionKeysAsync(List<string> keys, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Distinct sessions among <paramref name="ownedIds"/> with a UI-origin queue row.</summary>
    Task<List<Guid>> ListSessionsWithUiQueueAsync(List<Guid> ownedIds, CancellationToken ct) => throw new NotSupportedException();

    Task<List<StandingRecoveryCandidate>> ListStandingRecoveryCandidatesAsync(CancellationToken ct) => throw new NotSupportedException();
    Task<List<StandingAgentWait>> ListStandingWaitsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The newest HerdrSupervisionHeld message for <paramref name="agentId"/> at or after <paramref name="heldAt"/>.</summary>
    Task<string?> FindHerdrHoldEvidenceAsync(Guid agentId, DateTime heldAt, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Error-or-worse incidents in the feed's recent window, with the resume-note and task correlations.</summary>
    Task<List<AttentionRecentIncidentRow>> ListRecentCriticalIncidentsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>
    /// CARD-2436 D-3: <see cref="AgentIncidentKind.RunnerForceRetired"/> incidents created at or after
    /// <paramref name="since"/>, untracked. Warning, so the recent-incident projection never includes them.
    /// </summary>
    Task<List<AgentIncident>> ListRunnerForceRetiredIncidentsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Names of <paramref name="agentIds"/>, keyed by agent.</summary>
    Task<Dictionary<Guid, string>> LoadAgentNamesAsync(List<Guid> agentIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Ingress incidents detected since <paramref name="since"/>.</summary>
    Task<List<ChannelIngressIncident>> ListIngressIncidentsSinceAsync(DateTimeOffset since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Enabled channels, projected to the binding the ingress row matches.</summary>
    Task<List<AttentionChannelBindingRow>> ListEnabledChannelBindingsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>OrchestratorInvestigation incidents since <paramref name="since"/> that name a session.</summary>
    Task<List<AttentionOrchestratorIncidentRow>> ListOrchestratorInvestigationsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>OrchestratorWorkspaceUnconfigured incidents since <paramref name="since"/> that name an agent.</summary>
    Task<List<AttentionOrchestratorWorkspaceRow>> ListOrchestratorWorkspaceIncidentsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Remote-control modal episodes that are still open.</summary>
    Task<List<RemoteControlModalEpisode>> ListOpenRemoteControlModalsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Status of <paramref name="sessionIds"/>.</summary>
    Task<List<AttentionSessionStatusRow>> ListSessionStatusesAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Agents that have a persistent session pointer.</summary>
    Task<List<AttentionPersistentAgentRow>> ListPersistentSessionAgentsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>QueuedInputNeverConverted incidents since <paramref name="since"/> that name a session.</summary>
    Task<List<AttentionQueuedInputIncidentRow>> ListQueuedInputIncidentsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary><paramref name="sessionIds"/> that are Starting, Running or Stopping.</summary>
    Task<List<Guid>> ListLiveSessionIdsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>An unresolved remote-control modal is open on <paramref name="sessionId"/>.</summary>
    Task<bool> HasOpenRemoteControlModalAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>LivenessProbeFailed incidents since <paramref name="since"/> whose reason starts with <c>bootSeq=</c>.</summary>
    Task<List<AttentionBootProbeRow>> ListBootProbeIncidentsAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Live sessions among <paramref name="sessionIds"/>, with whether an open task owns each.</summary>
    Task<List<AttentionLiveBootSessionRow>> ListLiveBootSessionsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Transcript kinds after <paramref name="bootSequence"/> on <paramref name="sessionId"/>.</summary>
    Task<List<string>> ListTranscriptKindsAfterAsync(Guid sessionId, long bootSequence, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Model holds that are uncleared and, when bounded, still disabled at <paramref name="now"/>, oldest hit first.</summary>
    Task<List<ModelAvailabilityHold>> ListActiveModelHoldsAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Parsed usage samples with a remaining percent observed since <paramref name="freshCutoff"/>.</summary>
    Task<List<SubscriptionUsageSample>> ListFreshUsageSamplesAsync(DateTime freshCutoff, CancellationToken ct) => throw new NotSupportedException();

    Task<List<AttentionSpecialistBlock>> ListSpecialistBlocksAsync(CancellationToken ct) => throw new NotSupportedException();

    Task<List<AttentionCheckEventRow>> LatestChecksAsync(int count, string supersededMarker, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>Specialist health rows that are neither Healthy nor Disabled.</summary>
    Task<List<StandingSpecialistHealth>> ListUnhealthySpecialistsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The agent is AlwaysOn.</summary>
    Task<bool> AgentIsAlwaysOnAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>A standing-specialist routing for the agent is disabled.</summary>
    Task<bool> SpecialistRoutingDisabledAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Supervision has the agent suspended, latched or held for Herdr.</summary>
    Task<bool> SpecialistSupervisionBlockedAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Compaction recoveries in an unresolved state.</summary>
    Task<List<CheckCompactionRecovery>> ListUnresolvedCompactionRecoveriesAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Capacity-recovery waits that are Exhausted.</summary>
    Task<List<CapacityRecoveryWait>> ListExhaustedCapacityWaitsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Enabled schedules whose last outcome misfired or that have a fire Claimed since before <paramref name="stuckBefore"/>.</summary>
    Task<List<Schedule>> ListMisfiredSchedulesAsync(DateTime stuckBefore, ScheduleFireOutcome[] misfireOutcomes, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The highest-numbered Claimed fire of <paramref name="scheduleId"/> claimed at or before <paramref name="stuckBefore"/>.</summary>
    Task<ScheduleFire?> FindStuckScheduleFireAsync(Guid scheduleId, DateTime stuckBefore, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Capability events at or after <paramref name="since"/>, newest first.</summary>
    Task<List<DelegationCapabilityEvent>> ListCapabilityEventsSinceAsync(DateTime since, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Names of <paramref name="capabilityIds"/>, keyed by capability.</summary>
    Task<Dictionary<Guid, string>> LoadCapabilityNamesAsync(List<Guid> capabilityIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Non-AlwaysOn, non-pool agents with no open task and no channel.</summary>
    Task<List<AttentionOutlivedAgentRow>> ListOutlivedAgentCandidatesAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Every project's path.</summary>
    Task<List<AttentionProjectPathRow>> ListProjectPathsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Distinct project ids of boards that have a live card.</summary>
    Task<List<Guid>> ListLiveCardProjectIdsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Running sessions among <paramref name="sessionIds"/>.</summary>
    Task<List<Guid>> ListRunningSessionIdsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The newest transcript timestamp of each session in <paramref name="idleIds"/>.</summary>
    Task<List<AttentionNewestTranscriptRow>> ListNewestTranscriptAtAsync(List<Guid> idleIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Names of <paramref name="boardIds"/>, keyed by board.</summary>
    Task<Dictionary<Guid, string>> LoadBoardNamesAsync(List<Guid> boardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Boards among <paramref name="boardIds"/> that have a live card.</summary>
    Task<List<Guid>> ListBoardsWithLiveCardsAsync(List<Guid> boardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>How many agents sit on each of <paramref name="boardIds"/>.</summary>
    Task<List<AttentionBoardAgentCountRow>> CountAgentsPerBoardAsync(List<Guid> boardIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The given sessions, projected to the disagreement row.</summary>
    Task<List<AttentionDisagreementSessionRow>> ListDisagreementSessionsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Agents whose persistent pointer is one of <paramref name="keys"/>.</summary>
    Task<List<AttentionStandingOwnerRow>> ListStandingSessionOwnersAsync(List<string> keys, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Tasks of <paramref name="ids"/> that name an agent.</summary>
    Task<List<AttentionDelegateOwnerRow>> ListDelegateSessionOwnersAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Tasks whose root is one of <paramref name="rootIds"/>.</summary>
    Task<List<AgentTask>> ListFamilyTasksAsync(List<Guid> rootIds, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Check events of <paramref name="ids"/>.</summary>
    Task<List<AttentionCheckEventRow>> ListCheckEventsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Sync debts that are Held or Pending.</summary>
    Task<List<AgentTaskSyncDebt>> ListOpenSyncDebtsAsync(CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Current unbound Clean findings on open cards or recent cardless Reviews.</summary>
    Task<List<AttentionUnboundReviewRow>> ListUnboundReviewsAsync(DateTime cardlessSince, CancellationToken ct) =>
        throw new NotSupportedException();
}

public sealed record CardPublicationFacts(List<PublicationCard> Cards, List<PublicationTask> Tasks,
    List<AgentTaskLanding> Operations, List<StageOutcome> Reviews);

public sealed record PublicationCard(Guid Id, Guid BoardId, string Identifier, CardStatus Status,
    bool Owned, bool Blocked, DateTime? ManualMoveAt);

public sealed record PublicationTask(Guid Id, Guid CardId, AgentTaskRole Role, WorkspaceMode Workspace,
    AgentTaskStatus Status, DateTime? CompletedAt, PipelineHandoffKind? NextStage, bool Pending);

public sealed record AttentionUnboundReviewRow(
    Guid ReviewId, Guid OutcomeId, Guid? CardId, Guid? BoardId, string Title, DateTime RecordedAt);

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

public sealed record AttentionBlockEventRow(Guid AgentTaskId, AgentTaskEventDto Event);

public sealed record AttentionMergeChildRow(Guid? ParentTaskId, Guid Id, DateTime CreatedAt);

public sealed record AttentionComplexityCellRow(AgentTaskRole? Role, TaskComplexity Complexity);

public sealed record AttentionStalledCardRow(
    Guid Id, Guid BoardId, string Identifier, string Title, DateTime? StartedAt, DateTime UpdatedAt);

public sealed record AttentionCardEnteredRow(Guid CardId, DateTime CreatedAt);

public sealed record AttentionCardLastTaskRow(
    Guid Id, Guid CardId, AgentTaskStatus Status, DateTime? CompletedAt, DateTime? DispatchedAt, DateTime CreatedAt,
    string? FailureReason);

public sealed record AttentionOpenSessionRow(
    Guid Id, SessionStatus Status, DateTime? EndedAt, string? FailureReason, SessionTerminationSource TerminationSource,
    int? ExitCode, SessionLaunchBlock? LaunchBlock, int? ExitSignal, string? ExitStopIntentJson);

public sealed record AttentionUncorrelatedReportRow(Guid Id, Guid? SessionId, string Message, DateTime CreatedAt);

public sealed record AttentionDelegationBriefRow(
    Guid AgentSessionId, string Body, QueuedMessageStatus Status, DateTime CreatedAt);

public sealed record AttentionClosedCardRow(
    Guid Id, string Identifier, Guid BoardId, CardStatus Status, DateTime? CompletedAt, string? TerminalReason,
    DateTime? ArchivedAt, string? ArchivedReason);

public sealed record AttentionTurnEndRow(
    Guid AgentSessionId, long Sequence, DateTime CreatedAt, string Kind, string? StopReason);

public sealed record AttentionReportTextRow(Guid AgentSessionId, string? Text);

public sealed record AttentionHoldEventRow(Guid AgentTaskId, DateTime At, Guid Id, AgentTaskEventType Type, string Detail);

public sealed record AttentionLandTask<T>(T Item, Guid? AgentId, Guid? CardId, string Title);

public sealed record AttentionLandNote(
    Guid Id, Guid TaskId, Guid? ParentSessionId, Guid? RequestId, Guid? QueueMessageId,
    LandNotificationKind Kind, LandNotificationState State, DateTime CreatedAt, string? LastErrorCode,
    string Body, Guid? AgentId, Guid? CardId, string Title, int? DeliveryAttempts);

public sealed record AttentionHistoricalLandEvent(
    Guid Id, DateTime At, string Detail, Guid TaskId, Guid? AgentId, Guid? CardId, string Title,
    AgentTaskReplyTo ReplyTo, AgentTaskStatus Status, bool Refused, bool Resolved);

public sealed record AttentionHistoricalLandGroup(int Count, List<AttentionHistoricalLandEvent> Recent)
{
    public AttentionHistoricalLandEvent Newest => Recent[0];
}

public sealed record AttentionParkedMessageRow(
    Guid Id, Guid AgentSessionId, string Body, QueuedMessageOrigin Origin, DateTime CreatedAt, int DeliveryAttempts,
    DateTime? LastDeliveryStartedAt, Guid? Generation, bool AbandonedRules, bool Unconfirmed, DeliveryVerdict? Verdict,
    SessionStatus Session, string? InboxFailure = null);

public sealed record AttentionParkedSessionCount(Guid SessionId, int Total, int NonAbandoned);

public sealed record AttentionParkedPage(List<AttentionParkedSessionCount> Counts, List<AttentionParkedMessageRow> Rows);

public sealed record AttentionOwedReportGroup(Guid SessionId, int Count, DateTime? Oldest);

public sealed record AttentionCallerNoteRow(
    Guid Id, Guid AgentSessionId, QueuedMessageOrigin Origin, Guid? SourceTaskId, string? ConversationKey, DateTime CreatedAt,
    int DeliveryAttempts);

public sealed record AttentionCallerNoteTaskRow(
    Guid Id, string Title, AgentTaskReplyTo ReplyTo, Guid? ParentSessionId, Guid? AgentId, AgentTaskStatus Status);

public sealed record AttentionCardlessSessionRow(Guid Id, DateTime StartedAt);

public sealed record AttentionStandingDetailsRow(Guid Id, string Name, string? PersistentSessionId, string Details);

public sealed record AttentionRecentIncidentRow(
    Guid Id, Guid? AgentId, Guid? SessionId, AgentIncidentKind Kind, AlertSeverity Severity, string Message,
    DateTime CreatedAt, string? FailureReason, Guid? TaskId);

public sealed record AttentionChannelBindingRow(string Provider, string ExternalId, Guid? AgentId, string? Title);

public sealed record AttentionOrchestratorIncidentRow(
    Guid Id, Guid? AgentId, Guid? SessionId, string Message, DateTime CreatedAt, string? FailureReason);

public sealed record AttentionOrchestratorWorkspaceRow(Guid? AgentId, Guid? SessionId, string Message, DateTime CreatedAt);

public sealed record AttentionSessionStatusRow(Guid Id, SessionStatus Status);

public sealed record AttentionPersistentAgentRow(Guid Id, string Name, string? PersistentSessionId);

public sealed record AttentionQueuedInputIncidentRow(
    Guid? AgentId, Guid? SessionId, AlertSeverity Severity, string Message, DateTime CreatedAt, string? FailureReason);

public sealed record AttentionBootProbeRow(
    Guid Id, Guid? AgentId, Guid? SessionId, AlertSeverity Severity, string Message, DateTime CreatedAt, string? FailureReason);

public sealed record AttentionLiveBootSessionRow(Guid Id, bool TaskOwned);

public sealed record AttentionOutlivedAgentRow(
    Guid Id, string Name, AgentStatus Status, string WorkingDirectory, Guid? BoardId, string? PersistentSessionId,
    DateTime CreatedAt, DateTime UpdatedAt);

public sealed record AttentionProjectPathRow(Guid Id, string? LocalRepositoryPath);

public sealed record AttentionNewestTranscriptRow(Guid SessionId, DateTime Newest);

public sealed record AttentionBoardAgentCountRow(Guid BoardId, int Count);

public sealed record AttentionDisagreementSessionRow(
    Guid Id, SessionStatus Status, string Cwd, string DefinitionName, DateTime? EndedAt, string? FailureReason);

public sealed record AttentionStandingOwnerRow(Guid Id, string Name, string? PersistentSessionId);

public sealed record AttentionDelegateOwnerRow(Guid SessionId, Guid AgentId, string? AgentName);

public sealed record AttentionCheckEventRow(Guid AgentTaskId, string Detail, DateTime At);

public sealed record AttentionSpecialistBlock(Guid TaskId, AgentTaskRole Role, Guid AgentId,
    Guid OwnerId, Guid SessionId, DateTime Since);
