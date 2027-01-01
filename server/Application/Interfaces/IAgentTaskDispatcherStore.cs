using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Pending tracker writes captured before one admission candidate, restored if that candidate rolls back.</summary>
public interface IAdmissionTracking
{
    bool OwnsTracking(object entity);

    void Reset(bool claimCommitted);
}

/// <summary>One queued task's latest admission-relevant event. Untracked.</summary>
public sealed record AdmissionQueueEvent(Guid Id, DateTime At);

/// <summary>Transcript columns the pool turn-start walk reads. Untracked.</summary>
public sealed record DispatcherTranscriptRow(Guid AgentSessionId, long Sequence, string Kind, DateTime CreatedAt, string? Text);

/// <summary>The ghost-seat activity read. LastTranscript is null when the session has no transcript row.</summary>
public sealed record GhostSeatActivity(DateTime LastSeenAt, DateTime? CodexTokenCountAt, DateTime? LastTranscript);

/// <summary>One queued task and its admission-retry row for the same revision. The task stays tracked.</summary>
public sealed record AdmissionQueueRow(AgentTask Task, AgentTaskAdmissionRetry? Fault);

/// <summary>Columns a busy scope lease compares. Untracked.</summary>
public sealed record BusyScopeRow(
    Guid Id, string Title, string? RepoPath, string WorkingDirectory, string? Scope,
    WorkspaceMode Workspace, string? WorktreeBranch);

/// <summary>Hold-index event columns. Untracked.</summary>
public sealed record HoldEventRow(Guid AgentTaskId, DateTime At, Guid Id, AgentTaskEventType Type, string Detail);

/// <summary>A running land request and its holder. Both untracked.</summary>
public sealed record RunningLandRow(AgentTask Holder, AgentTaskLandRequest Request);

/// <summary>
/// CARD-0743: the step times of a task's current land request and landing operation. <see cref="Phase"/> and the
/// times below it are null when the task has no operation.
/// </summary>
public sealed record LandProgressRow(bool RequestRunning, DateTime? LastAttemptAt)
{
    public LandPhase? Phase { get; init; }
    public DateTime? CreatedAt { get; init; }
    public DateTime? UpdatedAt { get; init; }
    public DateTime? RebaseStartedAt { get; init; }
    public DateTime? PreparedAt { get; init; }
    public DateTime? VerificationStartedAt { get; init; }
    public DateTime? VerifiedAt { get; init; }
    public DateTime? PushStartedAt { get; init; }
    public DateTime? CanonicalAdvanceStartedAt { get; init; }
    public DateTime? CleanupStartedAt { get; init; }
}

/// <summary>Delivery-watchdog session columns. Untracked.</summary>
public sealed record DeliverySessionSnap(
    Guid Id, SessionStatus Status, DateTime? LaunchResumedAt, GrokRulesState GrokRulesState,
    string? FailureReason, DateTime? EndedAt, DateTime? StartedAt, string? RunnerId);

/// <summary>The brief row the delivery watchdog reads. Untracked.</summary>
public sealed record DeliveryBriefRow(
    Guid Id, DateTime CreatedAt, QueuedMessageStatus Status, int DeliveryAttempts,
    DateTime? SentAt, DateTime? CanceledAt, DateTime? LastDeliveryStartedAt, DeliveryVerdict? DeliveryVerdict,
    string Body);

/// <summary>An uncorrelated-report incident the delivery watchdog considers. Untracked.</summary>
public sealed record UncorrelatedIncidentRow(Guid? SessionId, DateTime CreatedAt);

/// <summary>Session status and start, untracked, for a brief-recovery hold.</summary>
public sealed record SessionClockRow(SessionStatus Status, DateTime? StartedAt);

/// <summary>Dead-session sweep columns. Untracked. Exit intent stays JSON; the caller parses it.</summary>
public sealed record DeadSessionSnapshotRow(
    Guid Id, SessionStatus Status, DateTime? EndedAt, string? FailureReason,
    SessionTerminationSource TerminationSource, int? ExitCode, SessionLaunchBlock? LaunchBlock,
    int? ExitSignal, string? ExitStopIntentJson, string? RunnerId, DateTime StartedAt);

/// <summary>An existing caller-note stamp. Untracked.</summary>
public sealed record LostCompletionNoteRow(DateTime CreatedAt, string? ContentDigest, Guid? NotificationId = null);

/// <summary>Session start and runner store for an absence certificate. Untracked.</summary>
public sealed record SessionStartRow(DateTime StartedAt, Guid? RunnerStoreId);

/// <summary>Locked-session recheck for an absent-launch hold. Untracked.</summary>
public sealed record HoldSessionFreshRow(
    SessionStatus Status, string? FailureReason, DateTime StartedAt, Guid? RunnerStoreId);

/// <summary>Database facts for one absent-launch decision. Messages are untracked, at most two.</summary>
public sealed record AbsentLaunchFacts(
    IReadOnlyList<SessionQueuedMessage> Messages, bool? KnownColumns, bool NeverWorking, bool EmptyTranscript);

/// <summary>Newest progress-stall incident on a session. Untracked.</summary>
public sealed record StallIncidentRow(DateTime CreatedAt, AlertSeverity Severity);

/// <summary>One open task the deferred-report sweep considers. Untracked.</summary>
public sealed record DeferredOpenTaskRow(
    Guid Id, Guid SessionId, AgentTaskRole Role, DateTime? ReportNudgedAt,
    long? ReportNudgedSequence, long? RepliedAtSequence);

/// <summary>One transcript boundary the deferred-report sweep re-reads. Untracked.</summary>
public sealed record BoundaryTranscriptRow(
    long Sequence, string? ApiCallId, DateTime CreatedAt, string Kind, string? StopReason);

/// <summary>A failure-reminder note's delivery columns. Untracked.</summary>
public sealed record FailureReminderNoteRow(Guid SourceTaskId, QueuedMessageStatus Status, int DeliveryAttempts);

/// <summary>A still-untyped pending check note. Untracked.</summary>
public sealed record PendingCheckNoteRow(
    Guid Id, Guid AgentSessionId, string? ConversationKey, DateTime CreatedAt, string Body, Guid? SourceLandNotificationId);

/// <summary>Parent session and root of one task. Untracked.</summary>
public sealed record TaskParentRootRow(Guid? ParentSessionId, Guid RootTaskId);

/// <summary>Park publication columns for a released-seat answer. Untracked.</summary>
public sealed record ParkedReleaseSnapshot(string SourceSha, string FullRef, Guid? SessionId);

/// <summary>Relaunch binding copied from the previous session. Untracked.</summary>
public sealed record PreviousSessionBinding(
    string DefinitionName, string? RunnerId, Guid? RunnerStoreId, string? RunnerCwd);

/// <summary>Pinned standing-agent profile columns. Untracked.</summary>
public sealed record DelegateProfileProjection(
    AgentKind Kind, bool IsEnabled, Guid? ActiveRevisionId, string? SourceDefinitionName,
    string DisplayName, string? ModelArgumentName);

/// <summary>Live session columns for a reuse brief. Untracked.</summary>
public sealed record ReuseSessionColumns(
    AgentKind AgentKind, string? RunnerCwd, DateTime StartedAt, string? RunnerId);

/// <summary>One pool-release task row. Untracked.</summary>
public sealed record PoolReleaseTaskRow(
    Guid AgentId, Guid Id, Guid RootTaskId, AgentTaskStatus Status, WorkspaceMode Workspace,
    DateTime? CompletedAt, string? RequestedModelAlias, bool Sourced);

/// <summary>Only the ownership and dispatch keys needed before the seat coordinator reloads the task.</summary>
public sealed record WarmPoolTaskRow(
    Guid Id, Guid AgentId, string RunnerId, AgentTaskStatus Status, Guid? SourceLandingOperationId);

/// <summary>Unfinished session columns the warm-pool sweep classifies. Untracked.</summary>
public sealed record UnfinishedSessionRow(
    Guid Id, SessionStatus Status, DateTime StartedAt, string? RunnerId);

public sealed record RunnerSeatRow(Guid SessionId, bool ShowInCapacityHold);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentTaskDispatcher</c> reads and writes. The caller's store is the scoped
/// context. Task, session, reply and queue ports, and the transaction ports, are the ones already registered for that
/// context: this store does not open a second context and does not re-implement their queries. Owned transactions
/// open at the provider default with <c>joinExisting</c> false. Admission tracking keeps original values, current
/// values, state and modified flags; <see cref="ITrackedValues"/> is current values only, so it is not that snapshot.
/// </summary>
public interface IAgentTaskDispatcherStore
{
    IAgentTaskStore Tasks { get; }

    IAgentSessionStore Sessions { get; }

    IAgentTaskReplyStore Replies { get; }

    ILandNotificationStore LandNotifications { get; }

    ISessionMessageQueueStore Queue { get; }

    IUnitOfWork UnitOfWork { get; }

    IRowLocks RowLocks { get; }

    IAdvisoryLocks AdvisoryLocks { get; }

    ISetBasedWriter SetBased { get; }

    ITaskDeadlineStore Deadlines { get; }

    ITaskProgressStore Progress { get; }

    IAgentTaskCheckStore Checks { get; }

    IAgentBundleAttachmentStore Bundles { get; }

    ICardSiblingInventoryStore SiblingInventory { get; }

    IBootPromptDeliveryHistoryStore BootPrompts { get; }

    IWorkspaceSlotReleaseStore WorkspaceSlots { get; }

    IDelegateBindRefusalRecoveryStore BindRefusals { get; }

    /// <summary>The scoped context instance, so a test can tell two scopes apart.</summary>
    object PersistenceIdentity { get; }

    int? CommandTimeout { get; set; }

    bool InTransaction { get; }

    Task SaveAsync(CancellationToken ct);

    Task<ITransactionScope> BeginAsync(CancellationToken ct);

    void Discard();

    void Add(object entity);

    void Remove(object entity);

    void Attach(object entity);

    /// <summary>Attaches the entity unchanged when the context does not track it; a tracked entity is left as it is.</summary>
    void AttachIfDetached(object entity);

    void Detach(object entity);

    Task ReloadAsync(object entity, CancellationToken ct);

    /// <summary>True when <paramref name="entity"/> is not tracked.</summary>
    bool IsDetached(object entity);

    /// <summary>Entities in the Added state, by reference, before a hold stages more.</summary>
    HashSet<object> CaptureAddedEntities();

    /// <summary>
    /// Tracked tasks, agents and sessions that are not Added. Admission rollback reloads these
    /// after the tracker is cleared.
    /// </summary>
    object[] TrackedClaimReloadEntities();

    /// <summary>
    /// Drops Added entities staged by an uncommitted hold, then reloads <paramref name="task"/>.
    /// A reload that fails detaches the task.
    /// </summary>
    Task DiscardUncommittedHoldAsync(object task, HashSet<object> addedBefore);

    /// <summary>Commits the open transaction. The caller has already checked one is open.</summary>
    Task CommitCurrentAsync(CancellationToken ct);

    /// <summary>Rolls back the open transaction. The caller has already checked one is open.</summary>
    Task RollbackCurrentAsync(CancellationToken ct);

    /// <summary>Disposes the open transaction. The caller has already checked one is open.</summary>
    ValueTask DisposeCurrentAsync();

    Task ExecuteSqlAsync(FormattableString sql, CancellationToken ct);

    /// <summary>
    /// The working read, tagged with the caller's file and member the way
    /// <c>SessionMessageQueueStore.IsWorkingAsync</c> tagged a direct call.
    /// </summary>
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerMemberName] string callerMember = "");

    Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerMemberName] string callerMember = "");

    Task<bool> BlocksGenericLaunchResumeAsync(Guid sessionId, DateTime startedAt, CancellationToken ct);

    Task<bool> ClosesSeatAsync(Guid physicalAgentId, CancellationToken ct);

    IAdmissionTracking CaptureAdmissionTracking(AgentTask task);

    Task<AgentTask?> ReadAdmissionRevisionAsync(Guid taskId, Guid revision, AgentTaskStatus status, CancellationToken ct);

    Task<int> UpdateAdmissionRevisionFailedAsync(
        Guid taskId, Guid revision, AgentTaskStatus status, Guid newRevision, string reason,
        AgentTaskFailureCode? failureCode, DateTime now, bool callerDebt, CancellationToken ct);

    Task<List<AgentTask>> ListStallCandidatesAsync(IReadOnlyCollection<Guid> ids, DateTime now, CancellationToken ct);

    Task<AdmissionQueueEvent?> LatestAdmissionQueueEventAsync(Guid taskId, string resumedPrefix, CancellationToken ct);

    Task PruneClosedQueuedAlertMarkersAsync(string kind, string resumedPrefix, CancellationToken ct);

    Task<bool> IsQueuedRevisionUnlockedAsync(Guid taskId, Guid revision, CancellationToken ct);

    Task<bool> SessionIsLiveAsync(Guid sessionId, string? expectedModelId, CancellationToken ct);

    Task<long> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<AgentIncident?> FindPooledWorkingIncidentAsync(Guid sessionId, string marker, CancellationToken ct);

    Task<List<DispatcherTranscriptRow>> ListTranscriptRowsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    Task<Dictionary<Guid, AgentTask>> ListTasksByIdsAsync(List<Guid> ids, CancellationToken ct);

    Task<Agent?> SingleAgentUntrackedAsync(Guid id, CancellationToken ct);

    Task<bool> HasTaskOnSeatAsync(Guid agentId, Guid sessionId, CancellationToken ct);

    Task<bool> GhostSeatHasOpenWorkAsync(Guid agentId, Guid sessionId, CancellationToken ct);

    Task<bool> HasSeatHoldAsync(
        Guid agentId, Guid sessionId, AgentTask task, Guid? reportEventId, DateTime cutoff, CancellationToken ct);

    const string UnpublishedSeat = "idle-delegate-unpublished";

    Task<bool> HasUnpublishedSeatIncidentAsync(Guid sessionId, DateTime startedAt, CancellationToken ct);

    Task<GhostSeatActivity?> ReadGhostSeatActivityAsync(
        Guid sessionId, DateTime startedAt, string? runnerId, Guid? runnerStoreId, CancellationToken ct);

    bool IsAdmissionStorageFailure(Exception ex);

    bool IsTransientAdmissionFailure(Exception ex);

    string? PostgresSqlState(Exception ex);

    string DispatchFailureDetail(Exception ex);

    string CapacityFailureLabel(Exception ex);

    Task<List<Guid>> ListReadyWorktreeTaskIdsAsync(CancellationToken ct);

    Task<int> CountLocalActiveTasksAsync(CancellationToken ct);

    Task ExpireOptionalWorkSkipLockedAsync(DateTime expiredAt, CancellationToken ct);

    Task<List<AdmissionQueueRow>> ListAdmissionQueueAsync(CancellationToken ct);

    Task<bool> AnyRetainedCapacityWaitAsync(CancellationToken ct);

    Task<List<BusyScopeRow>> ListBusyScopeHoldersAsync(CancellationToken ct);

    Task<List<AgentTask>> ListReturningCapacityTasksAsync(CancellationToken ct);

    Task<int> CountRunnerCountedTasksAsync(string runnerId, CancellationToken ct);

    Task<int> DeferDispatchNotBeforeAsync(Guid taskId, Guid token, DateTime retryAt, CancellationToken ct);

    Task<List<string>> ListMirrorOwnerStoreIdsAsync(
        Guid taskId, int attempt, string runnerId, Guid preparationId, string? branch, string? baseSha, string? path, CancellationToken ct);

    Task<bool> TaskRowExistsAsync(Guid taskId, CancellationToken ct);

    Task<List<RunnerSeatRow>> ListRunnerSeatsAsync(string runnerId, bool excludeRetainedSessions, CancellationToken ct);

    Task<int> CountPendingLaunchTasksAsync(string runnerId, Guid exceptTaskId, CancellationToken ct);

    Task<bool> TaskHasParkAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> ReadQueuedTaskSkipLockedAsync(Guid taskId, CancellationToken ct);

    Task<List<HoldEventRow>> ListHoldEventsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct);

    Task<List<RunningLandRow>> ListRunningLandRequestsAsync(CancellationToken ct);

    Task<LandProgressRow?> FindLandProgressAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> FindParkedPinnedTaskAsync(Guid agentId, Guid exceptTaskId, CancellationToken ct);

    Task<AgentTask?> FindBusyStandingTaskAsync(Guid agentId, Guid exceptTaskId, Guid sessionId, CancellationToken ct);

    Task<CapacityRecoveryWait?> FindUnfinishedCapacityWaitAsync(Guid taskId, AgentKind kind, CancellationToken ct);

    Task<CapacityRecoveryProviderState?> FindCapacityProviderAsync(AgentKind kind, CancellationToken ct);

    Task<List<AgentTask>> ListRoutingBlockedTasksAsync(string exhaustedPrefix, CancellationToken ct);

    Task<Dictionary<Guid, int>> CountReroutedEventsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct);

    Task<List<AgentTask>> ListEscalatableRunningTasksAsync(CancellationToken ct);

    Task<AgentTask> RequireTrackedTaskAsync(Guid taskId, CancellationToken ct);

    Task<List<AgentTask>> ListDeliverySuspectsAsync(DateTime cutoff, CancellationToken ct);

    Task<List<DeliverySessionSnap>> ListDeliverySessionSnapsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct);

    Task<DeliveryBriefRow?> FindDeliveryBriefAsync(Guid sessionId, DateTime? dispatchedAt, string marker, CancellationToken ct);

    Task<List<UncorrelatedIncidentRow>> ListUncorrelatedIncidentsAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindTrackedSessionAsync(Guid sessionId, CancellationToken ct);

    Task<AgentTaskLandNotification> RequireLandNotificationAsync(Guid notificationId, CancellationToken ct);

    Task<bool> HasWorkingActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct);

    Task<SessionClockRow?> ReadSessionClockAsync(Guid sessionId, CancellationToken ct);

    Task<string?> SessionRunnerIdAsync(Guid sessionId, CancellationToken ct);

    Task<int> ClaimCheckScheduleAsync(
        Guid taskId, DateTime? seenNextCheckAt, int seenCheckCount, DateTime? nextCheckAt, int checkCount, CancellationToken ct);

    Task<bool> CallerSessionIsListeningAsync(Guid parentSessionId, CancellationToken ct);

    /// <summary>Every Queued, Dispatched or Working task: what <see cref="DispatchConcurrencyPolicy.Count"/> counts.</summary>
    Task<List<TaskPopulationRow>> ListDispatchPopulationAsync(CancellationToken ct);

    Task<AgentTask?> LockPreviousTokenOwnerAsync(Guid sessionId, Guid claimedId, CancellationToken ct);

    Task<Guid?> StandingSpecialistOwnerIdAsync(Guid physicalAgentId, CancellationToken ct);

    Task<Agent?> LockAgentForUpdateAsync(Guid agentId, CancellationToken ct);

    Task<AgentTask?> ClaimQueuedTaskSkipLockedAsync(Guid taskId, Guid concurrencyToken, DateTime claimTime, CancellationToken ct);

    /// <summary>Tracked checkout event whose warning drafts the winning task claim consumes.</summary>
    Task<AgentTaskEvent?> FindPendingCheckoutWarningsAsync(Guid taskId, CancellationToken ct);

    Task<int> CancelExpiredOptionalWorkAsync(Guid taskId, DateTime expiredAt, Guid expiryToken, CancellationToken ct);

    Task<int> StampParkResumeSessionAsync(Guid taskId, int previousAttempt, Guid? releaseId, Guid resumeSessionId, CancellationToken ct);

    Task<int> FailArm2ConditionalAsync(
        Guid taskId, Guid token, Guid? sessionId, DateTime? dispatchedAt, long? repliedAtSequence,
        string reason, DateTime now, Guid newToken, CancellationToken ct);

    /// <summary>
    /// CARD-2145: the never-started failure's conditional update. It matches the captured status, token, session and
    /// attempt, and writes the failure with that session and attempt. Returns the rows updated.
    /// </summary>
    Task<int> FailNeverStartedConditionalAsync(
        Guid taskId, AgentTaskStatus capturedStatus, Guid capturedToken, Guid? capturedSessionId, int capturedAttempt,
        string reason, DateTime now, Guid newToken, CancellationToken ct);

    /// <summary>Cancels the session's dispatched specialist check when its subject is already settled.</summary>
    Task<bool> CancelSettledSubjectCheckAsync(Guid sessionId, DateTime utcNow, CancellationToken ct);

    Task<AgentSession?> LockSessionForUpdateUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<List<AgentTask>> ListDeadSessionCandidatesAsync(string deadSessionPrefix, CancellationToken ct);

    Task<List<DeadSessionSnapshotRow>> ListDeadSessionSnapshotsAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct);

    /// <summary>Tracked <c>Any</c>, matching the dead-session and overdue gates.</summary>
    Task<bool> SessionHasTranscriptAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Tracked <c>Count</c>, matching the overdue log.</summary>
    Task<int> CountSessionTranscriptsAsync(Guid sessionId, CancellationToken ct);

    Task<LostCompletionNoteRow?> FindLostDeadSessionNoteAsync(Guid taskId, DateTime? completedAt, CancellationToken ct);

    Task<SessionStartRow?> ReadSessionStartAsync(Guid sessionId, CancellationToken ct);

    Task<AbsentLaunchFacts> ReadAbsentLaunchFactsAsync(
        AgentTask task, Guid sessionId, string marker, string correlationPrefix,
        string siblingInspectionPending, string siblingInspectionCapacity, string siblingIntegrationUnknown,
        IEnumerable<string> messageColumns, CancellationToken ct);

    Task<HoldSessionFreshRow?> ReadHoldSessionFreshAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Dispatched or Working tasks that already have a session and a dispatch time. Tracked.</summary>
    Task<List<AgentTask>> ListOpenClockTasksAsync(CancellationToken ct);

    Task<bool> HasUnresolvedApiErrorRecoveryAsync(Guid sessionId, CancellationToken ct);

    Task<DateTime?> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedSingleAsync(Guid sessionId, CancellationToken ct);

    Task<StallIncidentRow?> FindLatestProgressStallAsync(Guid sessionId, CancellationToken ct);

    Task<bool> AgentExistsUntrackedAsync(Guid agentId, CancellationToken ct);

    /// <summary>Tracked id lookup by persistent session text. Null when no agent matches.</summary>
    Task<Guid?> FindAgentIdByPersistentSessionAsync(string sessionIdText, CancellationToken ct);

    Task<bool> ChatChannelHasAgentAsync(Guid agentId, CancellationToken ct);

    Task<bool> HasProviderSignInIncidentAsync(string episodeKey, CancellationToken ct);

    Task<List<DeferredOpenTaskRow>> ListDeferredOpenTasksAsync(CancellationToken ct);

    Task<bool> TaskIsOpenAsync(Guid taskId, CancellationToken ct);

    Task<BoundaryTranscriptRow?> FindBoundaryTranscriptAsync(Guid sessionId, long sequence, CancellationToken ct);

    Task<bool> HasAssistantTextAsync(Guid sessionId, string apiCallId, string assistantTextKind, CancellationToken ct);

    Task<List<AgentTask>> ListDueScheduledChecksAsync(DateTime now, CancellationToken ct);

    Task<List<AgentTask>> ListDueFailureRemindersAsync(DateTime now, CancellationToken ct);

    Task<List<FailureReminderNoteRow>> ListFailureReminderNotesAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct);

    Task<List<Guid>> ListDueDeliveryFailureIdsAsync(DateTime now, CancellationToken ct);

    Task<List<PendingCheckNoteRow>> ListPendingUntypedCheckNotesAsync(CancellationToken ct);

    Task<bool> IsLegacyCheckNoteAsync(Guid notificationId, CancellationToken ct);

    Task<TaskParentRootRow?> ReadTaskParentRootAsync(Guid taskId, CancellationToken ct);

    Task<List<Guid>> ListReleasedSeatAnswerTaskIdsAsync(CancellationToken ct);

    /// <summary>Tracked <c>Single</c> by id. Throws when the row is missing or duplicated.</summary>
    Task<AgentTask> RequireTrackedTaskSingleAsync(Guid taskId, CancellationToken ct);

    Task<SessionQueuedMessage?> FindRulesBriefTrackedAsync(Guid sessionId, Guid taskId, CancellationToken ct);

    Task<SessionQueuedMessage?> FindReleasedAnswerReceiptAsync(Guid sessionId, Guid taskId, string digest, CancellationToken ct);

    Task<bool> AnswerReceiptMatchesAsync(
        Guid sessionId, string body, long? baselineSequence, DateTime? deliveryStartedAt,
        int clockToleranceSeconds, CancellationToken ct);

    Task<ParkedReleaseSnapshot?> FindParkedReleaseSnapshotAsync(
        Guid taskId, int attempt, Guid releaseId, CancellationToken ct);

    Task<Guid?> ReadReleasedAnswerSessionIdAsync(Guid? releaseId, CancellationToken ct);

    Task<bool> ReleasedAnswerReleaseConfirmedAsync(Guid? releaseId, Guid taskId, int attempt, CancellationToken ct);

    Task<PreviousSessionBinding?> ReadPreviousSessionBindingAsync(Guid sessionId, CancellationToken ct);

    Task<DelegateProfileProjection?> ReadDelegateProfileAsync(Guid profileId, CancellationToken ct);

    /// <summary>Untracked park row in Parked, ResumePending, or Resumed. Null when none matches.</summary>
    Task<AgentTaskPark?> FindParkedResumeAsync(Guid taskId, int attempt, Guid? releaseId, CancellationToken ct);

    Task<string?> NewestWarningDetailSinceAsync(Guid taskId, DateTime since, CancellationToken ct);

    /// <summary>Unfiltered sum of <c>CostUsd</c> on the root. Tracked query, coalesced to zero.</summary>
    Task<decimal> SumRootCostUsdAsync(Guid rootId, CancellationToken ct);

    Task<HashSet<Guid>> ListAllSessionIdsAsync(CancellationToken ct);

    Task<bool> HasWarningDetailAsync(Guid taskId, string detail, CancellationToken ct);

    Task<DateTime?> LatestDispatchOrRetryAtAsync(Guid taskId, CancellationToken ct);

    Task<int> CountWarningsSinceAsync(Guid taskId, string detail, DateTime? after, CancellationToken ct);

    Task<string?> NewestHeldDetailAsync(Guid taskId, CancellationToken ct);

    Task<bool> HasOpenReservationAsync(Guid agentId, CancellationToken ct);

    Task<bool> HasRequestedAliasTaskAsync(Guid agentId, CancellationToken ct);

    /// <summary>Tracked warm-pool rows. The correlated reservation and alias filters stay in the query.</summary>
    Task<List<Agent>> ListWarmPoolAgentsAsync(
        AgentModelLevel modelLevel, Guid? projectId, AgentKind kind, string? runnerId, CancellationToken ct);

    Task<List<Guid>> ListSessionsWithEffectiveModelAsync(
        IReadOnlyList<Guid> sessionIds, string effectiveModelId, CancellationToken ct);

    Task<string?> ReadProjectProviderEndpointsJsonAsync(Guid projectId, CancellationToken ct);

    /// <summary>Tracked <c>Any</c> of another Dispatched or Working task on this live session.</summary>
    Task<bool> SessionHasOtherOpenTaskAsync(Guid agentId, Guid exceptTaskId, Guid sessionId, CancellationToken ct);

    Task<Guid?> PreviousSessionRootAsync(
        Guid sessionId, Guid exceptTaskId, DateTime? dispatchedBefore, CancellationToken ct);

    Task<ReuseSessionColumns?> ReadReuseSessionColumnsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Tracked pool delegates the release sweep may own. No <c>AsNoTracking</c>.</summary>
    Task<List<Agent>> ListUnownedPoolCandidatesAsync(CancellationToken ct);

    Task<Dictionary<Guid, SessionStatus>> ListLiveSessionStatusesAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    Task<List<PoolReleaseTaskRow>> ListPoolReleaseTasksAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    Task<List<Guid>> ListIncidentAgentIdsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    /// <summary>Tracked retirable pool rows. The reservation filter stays correlated.</summary>
    Task<List<Agent>> ListRetirablePoolAgentsAsync(CancellationToken ct);

    Task<List<WarmPoolTaskRow>> ListWarmPoolRunnerTasksNewestFirstAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    Task<List<UnfinishedSessionRow>> ListUnfinishedSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    Task<List<Guid>> ListBusyAgentIdsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    Task<List<Guid>> ListSourcedOwnerIdsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    Task<Dictionary<Guid, DateTime>> LatestTranscriptAtBySessionAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    /// <summary>Tracked terminal sourced tasks. The caller mutates cleanup residue.</summary>
    Task<List<AgentTask>> ListTerminalSourcedTasksAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    Task<List<VerificationExecution>> ListVerificationExecutionsUntrackedAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// Untracked transcript query. The Application statics compose it; Persistence cannot call them.
    /// </summary>
    IQueryable<TranscriptEntry> UntrackedTranscripts();

    Task<List<Guid>> MaterializeIdsAsync(IQueryable<Guid> query, CancellationToken ct);

    /// <summary>Tracked <c>Any</c> of a runner-build-stale incident for the session.</summary>
    Task<bool> HasRunnerBuildStaleIncidentAsync(Guid sessionId, CancellationToken ct);
}
