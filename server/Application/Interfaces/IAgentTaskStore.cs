using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Who a task-id lookup is allowed to see. Unscoped is every task.</summary>
public enum TaskLookupKind { All, ChildOfTask, ChildOfSession }

/// <summary>The filter <c>GetWatchStatus</c> applies before the short-id lookup and the row read.</summary>
public readonly record struct TaskLookupScope(TaskLookupKind Kind, Guid? Id)
{
    public static TaskLookupScope All { get; } = new(TaskLookupKind.All, null);

    public static TaskLookupScope ChildOfTask(Guid id) => new(TaskLookupKind.ChildOfTask, id);

    public static TaskLookupScope ChildOfSession(Guid id) => new(TaskLookupKind.ChildOfSession, id);
}

/// <summary>The delegation-hash assignment projection. Untracked. Session is null when the task has none.</summary>
public sealed record DelegationAssignmentRow(Guid Id, int Attempt, AgentTaskStatus Status, SessionStatus? Session);

/// <summary>The card columns create admission compares. Untracked, one row.</summary>
public sealed record AgentTaskCardAdmissionRow(
    CardStatus Status, DateTime? ArchivedAt, Guid BoardId, string Identifier, Guid? WorkflowRunId,
    RequiredPlatform Platform, CardVerificationPolicy CodePolicy, CardVerificationPolicy ReviewPolicy);

/// <summary>One status bucket of the non-specialist fleet.</summary>
public sealed record AgentTaskStatusCount(AgentTaskStatus Status, int Count);

/// <summary>CARD-2933: the unscoped task totals; <see cref="ByStatus"/> holds only statuses with tasks.</summary>
public sealed record AgentTaskTotals(IReadOnlyList<AgentTaskStatusCount> ByStatus, int Runs, decimal TotalCostUsd);

/// <summary>The columns a scoped list summary partitions in memory.</summary>
public sealed record AgentTaskScopeCandidateRow(
    Guid Id, Guid RootTaskId, AgentTaskStatus Status, decimal CostUsd, Guid? CardId, Guid? ProjectId);

/// <summary>A card joined to its board and project, for the list scope labels.</summary>
public sealed record AgentTaskCardScopeRow(
    Guid Id, string Identifier, Guid BoardId, string BoardName, Guid ProjectId, string ProjectName);

/// <summary>A board joined to its project, for a scope the page asked for and no card named.</summary>
public sealed record AgentTaskBoardScopeRow(Guid Id, string Name, Guid ProjectId, string ProjectName);

/// <summary>A project's display name.</summary>
public sealed record AgentTaskProjectNameRow(Guid Id, string Name);

/// <summary>CARD-2806: a session that a usage wall took from its task and whose end is not proven.</summary>
public sealed record UnendedWalledSession(Guid TaskId, Guid SessionId, string? RunnerId);

/// <summary>A running writer the scope-overlap check compares in memory.</summary>
public sealed record RunningWriterRow(
    Guid Id, string Title, string WorkingDirectory, string? RepoPath, string? Scope,
    WorkspaceMode Workspace, string? WorktreeBranch);

/// <summary>One published park's confirmed-release and admitted-release answers.</summary>
public readonly record struct ParkReplyFact(bool Confirmed, bool Admitted);

/// <summary>The park columns the continuation receipt check reads.</summary>
public readonly record struct ParkReceiptFact(Guid? RunnerSeatReleaseId, Guid? PublicationReceiptId, AgentTaskParkState State);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentTaskService</c> reads and writes. The caller's store is the scoped
/// context. Re-exported stores are built on that same context. Owned transactions open at the provider default with
/// <c>joinExisting</c> false. The card fence is <c>SELECT 1 FROM "Cards" … FOR NO KEY UPDATE</c>. The handoff fence
/// is <c>SELECT 1 FROM "PipelineHandoffActions" … FOR UPDATE</c>. The host budget lock is the literal
/// <c>pg_advisory_xact_lock(hashtext('antiphon-host-budget'))</c>. Answer admission locks
/// <c>SELECT "Id" … FOR UPDATE</c> on the task, the release, the session, and the agent when one is set. The poll
/// stamp and the park resume updates stay conditional <c>ExecuteUpdate</c>s.
/// </summary>
public interface IAgentTaskStore
{
    bool InTransaction { get; }

    ITaskWorkspaceContextStore TaskWorkspaceContexts { get; }

    IUnitOfWork UnitOfWork { get; }

    IRowLocks RowLocks { get; }

    IAgentTaskCardBinderStore CardBinder { get; }

    IReviewRoundReader ReviewRounds { get; }

    IAdvisoryLocks AdvisoryLocks { get; }

    IDelegationOpenGateStore OpenGate { get; }

    IFailedTaskSessionOwnershipStore FailedOwnership { get; }

    ICeilingHoldFactsStore CeilingHolds { get; }

    ILandCompletionFactsStore LandCompletion { get; }

    ICapacityRecoveryStore CapacityRecovery { get; }

    ITerminalTaskResidueStore TerminalResidue { get; }

    IMergeHelperOutcomeStore MergeHelper { get; }

    IDispatchModelAliasStore ModelAlias { get; }

    ICommitRecoveryObligationsStore CommitRecovery { get; }

    IPoolDelegateReleaseStore PoolRelease { get; }

    /// <summary>Null when a transaction is already open. Otherwise a new default-isolation transaction.</summary>
    Task<ITransactionScope?> BeginIfNoneAsync(CancellationToken ct);

    /// <summary>A new default-isolation transaction. An open one is an error, as <c>BeginTransaction</c> was.</summary>
    Task<ITransactionScope> BeginAsync(CancellationToken ct);

    Task SaveAsync(CancellationToken ct);

    void AddTask(AgentTask task);

    void AddTaskEvent(AgentTaskEvent taskEvent);

    void AddNotification(AgentTaskLandNotification notification);

    AgentTaskLandNotification? LocalCompletion(Guid taskId, DateTime? completedAt);

    void AddIncident(AgentIncident incident);

    void AddQueuedMessage(SessionQueuedMessage message);

    void RemoveAgent(Agent agent);

    Task ReloadAsync(object entity, CancellationToken ct);

    Task<AgentTask?> FindTaskByTokenHashAsync(string hash, CancellationToken ct);

    Task<AgentSession?> FindSessionByDelegationHashAsync(string hash, CancellationToken ct);

    Task<bool> IsStandingOrchestratorSessionAsync(Guid agentId, Guid sessionId, string bundle, CancellationToken ct);

    Task<bool> DelegationHashMatchesSessionAsync(string hash, CancellationToken ct);

    Task<DelegationCapability?> FindCapabilityByTokenHashAsync(string hash, CancellationToken ct);

    Task<DelegationAssignmentRow?> ReadAssignmentByTokenHashAsync(string hash, CancellationToken ct);

    Task<bool> ReviewerExecutionIsCurrentAsync(Guid runId, int iteration, string group, Guid nodeId, CancellationToken ct);

    Task<AgentTask> RequireTaskUntrackedFirstAsync(Guid id, CancellationToken ct);

    /// <summary>GitHub #235: the card's owner login, or null. Untracked.</summary>
    Task<string?> CardOwnerLoginAsync(Guid cardId, CancellationToken ct);

    Task<AgentTask> RequireTaskUntrackedSingleAsync(Guid id, CancellationToken ct);

    Task<AgentTask?> FindTaskUntrackedAsync(Guid id, CancellationToken ct);

    Task<AgentTask?> FindTaskUntrackedSingleOrDefaultAsync(Guid id, CancellationToken ct);

    Task<AgentTask?> FindTaskTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>Lock before reading the attempt and recipient. Only interactive cancellation limits the row wait.</summary>
    Task<AgentTask?> LockForCancellationAsync(Guid id, bool interactive, CancellationToken ct);

    Task<bool> TryLockQueuedRevisionAsync(Guid id, Guid revision, CancellationToken ct);

    Task<Agent?> FindAgentUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The agent's supervision row, or null. Untracked, and does not create one.</summary>
    Task<AgentSupervisionState?> FindSupervisionStateUntrackedAsync(Guid agentId, CancellationToken ct);

    Task<Agent?> FindAgentTrackedAsync(Guid id, CancellationToken ct);

    Task<Agent?> FindAgentUntrackedSingleOrDefaultAsync(Guid? id, CancellationToken ct);

    Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct);

    Task<AgentTask?> FindLatestBlockedOnAgentAsync(Guid agentId, CancellationToken ct);

    Task<bool> SessionIsLiveAsync(Guid blockedSessionId, CancellationToken ct);

    Task<int> CountOnRootAsync(Guid root, CancellationToken ct);

    Task<decimal> SumCostOnRootAsync(Guid root, CancellationToken ct);

    Task<Guid?> FindCardBoardIdAsync(Guid boundCardId, CancellationToken ct);

    Task<bool?> FindProjectCommitOnSettleAsync(Guid pid, CancellationToken ct);

    Task<List<AgentTaskLanding>> ListLandingsAsync(Guid ownerId, CancellationToken ct);

    Task<AgentTaskCardAdmissionRow> ReadCardAdmissionAsync(Guid cardId, CancellationToken ct);

    Task LockCardForNoKeyUpdateAsync(Guid admissionCardId, CancellationToken ct);

    Task<Card> RequireCardUntrackedAsync(Guid admissionCardId, CancellationToken ct);

    Task LockHandoffForUpdateAsync(Guid actionId, CancellationToken ct);

    Task<PipelineHandoffAction?> FindHandoffTrackedAsync(Guid actionId, CancellationToken ct);

    Task<bool> HandoffSettlementMatchesAsync(PipelineHandoffAction handoff, AgentTask predecessor, CancellationToken ct);

    Task<string?> SuccessorFenceReasonAsync(AgentTask predecessor, CancellationToken ct);

    Task<CardWorkflowRun?> FindWorkflowRunUntrackedAsync(Guid runId, CancellationToken ct);

    Task<bool> CardHasOpenBlockerAsync(Guid cardId, CancellationToken ct);

    Task LockHostBudgetAsync(CancellationToken ct);

    Task<int?> FindHostBudgetMaxAsync(string host, CancellationToken ct);

    Task<int> CountHostOccupiedAsync(string? runnerId, CancellationToken ct);

    Task<RequiredPlatform?> FindTaskRequiredPlatformAsync(Guid priorId, CancellationToken ct);

    Task<RequiredPlatform?> FindCardRequiredPlatformAsync(Guid cardId, CancellationToken ct);

    Task<string?> CompletionHeaderAsync(Guid taskId, CancellationToken ct);

    Task<string?> FindAgentLaunchEnvJsonAsync(Guid agentId, CancellationToken ct);

    Task<string?> FindPersistentSessionLaunchEnvJsonAsync(string persistentSessionId, CancellationToken ct);

    Task<Guid?> FindSessionCardProjectAsync(Guid sessionId, CancellationToken ct);

    Task<Guid?> FindPersistentAgentProjectAsync(string persistentSessionId, CancellationToken ct);

    Task<Agent> ResolveStandingAgentAsync(string reference, string fieldName, CancellationToken ct);

    /// <summary>
    /// CARD-2933: the unscoped task totals in one statement: every non-specialist task counted by status (zero buckets left
    /// out), the distinct roots and the summed cost. It replaced three serial aggregates on the every-page summary poll.
    /// </summary>
    Task<AgentTaskTotals> LoadNonSpecialistTotalsAsync(CancellationToken ct);

    Task<List<AgentTaskScopeCandidateRow>> ListNonSpecialistScopeRowsAsync(CancellationToken ct);

    /// <summary>
    /// Tasks for a list, oldest first, without their long texts: Goal, Result, NextHandoff and the check, base and progress
    /// snapshots are empty in these rows. Do not change and save them.
    /// </summary>
    Task<List<AgentTask>> LoadListCandidatesAsync(
        Guid? rootId, IReadOnlyCollection<AgentTaskStatus>? statuses, bool includeChecks, DateTime? since,
        bool landPending, CancellationToken ct);

    /// <summary>Id, parent and cost of every task of these families; nothing else is set. For AgentTaskCostWalk.</summary>
    Task<List<AgentTask>> LoadFamilyCostsAsync(IReadOnlyCollection<Guid> rootIds, bool includeChecks, CancellationToken ct);

    Task<Guid> ResolveTaskIdAsync(string idOrShortId, TaskLookupScope scope, CancellationToken ct);

    Task<AgentTask?> FindTaskInScopeAsync(Guid id, TaskLookupScope scope, CancellationToken ct);

    Task<bool> HasSettlementEventAsync(
        Guid taskId, AgentTaskEventType eventType, DateTime completedAt, Guid eventId, CancellationToken ct);

    Task<List<string?>> ListLegacyCompletionSnapshotsAsync(
        Guid taskId, AgentTaskEventType eventType, DateTime completedAt, CancellationToken ct);

    Task<int> StampPolledReportAsync(Guid id, AgentTask task, Guid pollingSessionId, string report, DateTime now, CancellationToken ct);

    Task<bool> CompletionNoteWasSentAsync(Guid id, DateTime now, CancellationToken ct);

    Task MarkDistillationFullReadAsync(Guid id, DateTime now, CancellationToken ct);

    Task<List<AgentTask>> ListByRootAsync(Guid rootTaskId, CancellationToken ct);

    Task<List<AgentTaskEventDto>> ListEventDtosAsync(Guid id, CancellationToken ct);

    Task<List<InternalDecisionQuestionHistoryDto>> ListQuestionHistoryAsync(Guid id, CancellationToken ct);

    Task<AgentTaskLanding?> FindActiveLandingAsync(Guid landingId, Guid taskId, CancellationToken ct);

    Task<AgentTaskLandRequest?> FindLandRequestAsync(Guid requestId, CancellationToken ct);

    Task<WorktreeCleanupAttempt?> FindCleanupAttemptAsync(Guid operationId, Guid requestId, CancellationToken ct);

    Task<WorktreeCleanupAttempt?> FindCleanupCaptureAsync(Guid operationId, Guid? currentCleanupRequestId, CancellationToken ct);

    Task<List<AgentTaskLandNotification>> ListLandNotesAsync(Guid taskId, CancellationToken ct);

    Task<AgentTaskEvent?> FindLegacyLandEventAsync(Guid taskId, CancellationToken ct);

    Task<AgentTaskLandNotification?> FindLegacyLandNoteAsync(Guid sourceEventId, CancellationToken ct);

    Task<List<VerificationExecution>> ListVerificationExecutionsAsync(Guid taskId, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedSingleOrDefaultAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IsSessionWorkingAsync(Guid sessionId, CancellationToken ct,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerMemberName] string callerMember = "");

    Task<bool> HasDispatchPromptAsync(Guid sessionId, DateTime? since, CancellationToken ct);

    Task<List<SessionQueuedMessage>> DispatchMessagesAsync(Guid sessionId, DateTime? since, CancellationToken ct);

    Task<DateTime?> LatestTranscriptAtAsync(Guid sessionId, CancellationToken ct);

    Task<TaskSupervisionNoticeState?> LatestFailureDelegateStateAsync(Guid taskId, int attempt, CancellationToken ct);

    Task<TaskParkSyncDto?> FindParkSyncAsync(AgentTask task, CancellationToken ct);

    Task<TaskSyncDebtDto?> FindSyncDebtAsync(AgentTask task, CancellationToken ct);

    Task<List<TaskSupervisionNotice>> ListSupervisionNoticesAsync(Guid taskId, CancellationToken ct);

    Task<StageOutcome> RequireStageOutcomeAsync(Guid id, CancellationToken ct);

    Task<AgentTask?> FindOpenSupersededReviewerAsync(
        Guid id, bool constrainGeneration, Guid? sessionId, int attempt, CancellationToken ct);

    Task<bool> SessionHasOtherOpenTaskAsync(Guid sessionId, Guid taskId, CancellationToken ct);

    Task<int> CountReroutedEventsAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// CARD-2806: the session the last usage wall of each task ended, while its row is live or its stop is still owed.
    /// That is over when the task was dispatched again or has failed, or when the operator accepted the risk for that
    /// session at a retry. A newer generation of the session is not the one that was stopped.
    /// </summary>
    Task<List<UnendedWalledSession>> ListUnendedWalledSessionsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct);

    Task<bool> HasUsageWallIncidentAsync(Guid sid, CancellationToken ct);

    Task<RunnerSeatRelease?> FindAttemptReleaseAsync(AgentTask task, CancellationToken ct);

    Task<RunnerSeatRelease?> FindConfirmedAttemptReleaseAsync(AgentTask task, CancellationToken ct);

    Task<bool> HasReleasePendingParkAsync(AgentTask task, Guid releaseId, CancellationToken ct);

    Task LockReleasedAnswerAsync(Guid taskId, Guid releaseId, Guid sessionId, Guid? agentId, CancellationToken ct);

    Task<List<AgentTaskEvent>> ListQuestionRoundsAsync(Guid taskId, CancellationToken ct);

    Task MarkParksResumePendingAsync(
        AgentTask task, RunnerSeatRelease release, DateTime resumeAt, Guid? resumeAnswerId, CancellationToken ct);

    Task<List<ParkReplyFact>> ListParkReplyFactsAsync(AgentTask task, CancellationToken ct);

    Task<bool> HasConfirmedPublishedParkAsync(AgentTask task, CancellationToken ct);

    Task<List<ParkReceiptFact>> ListAttemptParkReceiptsAsync(AgentTask task, CancellationToken ct);

    Task<Guid?> FindSeatReleaseSessionAsync(Guid? releaseId, CancellationToken ct);

    Task<AgentTaskPark?> FindContinuationParkAsync(AgentTask task, Guid? answerReleaseId, CancellationToken ct);

    Task MarkParkResumedAsync(AgentTaskPark continuation, int resumedAttempt, Guid? resumeAnswerId, DateTime now, CancellationToken ct);

    Task<bool> HasPoolReservationAsync(Guid id, CancellationToken ct);

    Task<AgentTask?> FindOtherOpenTaskAsync(Guid id, Guid exceptTaskId, CancellationToken ct);

    Task<List<AgentTaskCardScopeRow>> ListCardScopeRowsAsync(List<Guid> cardIds, CancellationToken ct);

    Task<AgentTaskBoardScopeRow?> FindBoardScopeRowAsync(Guid requestedBoard, CancellationToken ct);

    Task<List<AgentTaskProjectNameRow>> ListProjectNamesAsync(List<Guid> projectIds, CancellationToken ct);

    Task<List<(Guid Id, string? EffectiveModelId)>> ListEffectiveModelsAsync(List<Guid> ids, CancellationToken ct);

    Task<(bool IsPoolDelegate, Guid? TuiProfileId)?> FindAgentPoolProfileAsync(Guid pinnedId, CancellationToken ct);

    Task<List<AgentTask>> ListLaunchFailureMatchesAsync(
        string trimmed, AgentTaskKind kind, AgentTaskRole role, AgentKind agentKind, CancellationToken ct);

    Task<bool> SessionExistsAsync(Guid parentSession, CancellationToken ct);

    Task<long> NextQueuedSequenceAsync(Guid parentSession, CancellationToken ct);

    Task<List<RunningWriterRow>> ListRunningWritersAsync(Guid taskId, CancellationToken ct);
}
