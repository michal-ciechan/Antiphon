using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Uncorrelated-incident columns the once-per-task evidence check reads. Untracked.</summary>
public sealed record ReplyIncidentStamp(Guid? SessionId, DateTime CreatedAt);

/// <summary>The live question-tool call after the latest turn boundary. Null tool text is an empty id.</summary>
public sealed record ReplyLiveQuestion(long Sequence, string ToolUseId);

/// <summary>A cancelled TurnEnd the interrupt arm reads. Untracked.</summary>
public sealed record ReplyInterruptBoundary(long Sequence, string? Uuid, string? StopReason);

/// <summary>One assistant-text row of a turn. The query projects, so the row is not tracked.</summary>
public sealed record ReplyTurnText(string? Text, string? ApiCallId, bool? IsApiError);

/// <summary>Enqueue and delivery times of a recorded closing-line nudge. Untracked.</summary>
public readonly record struct ReplyNudgeTimes(DateTime CreatedAt, DateTime? SentAt);

/// <summary>Status and send time of a queue row the re-arm check reads. Untracked.</summary>
public readonly record struct ReplyQueueStatus(QueuedMessageStatus Status, DateTime? SentAt);

/// <summary>A running non-specialist writer the overlap check compares in memory. Untracked.</summary>
public sealed record ReplyRunningScopeRow(Guid Id, string WorkingDirectory, string? RepoPath, string? Scope);

/// <summary>The persisted task columns a settlement concurrency loss re-reads. Untracked.</summary>
public sealed record ReplyPersistedTask(AgentTaskStatus Status, DateTime? CompletedAt, int Attempt, Guid? AgentSessionId);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentTaskReplyService</c> reads and writes. The caller's store is one
/// scoped context. Re-exported stores are built on that same context. Owned transactions open at the provider
/// default with <c>joinExisting</c> false. The review repair lock is
/// <c>SELECT 1 FROM "AgentTasks" WHERE "Id" = … FOR UPDATE</c>. Queue holds clear through
/// <see cref="ISetBasedWriter"/>. The nudge stamp saves on a second context built from the caller's options.
/// </summary>
public interface IAgentTaskReplyStore
{
    IUnitOfWork UnitOfWork { get; }

    IRowLocks RowLocks { get; }

    ISetBasedWriter SetBased { get; }

    ITaskWorkspaceContextStore WorkspaceContexts { get; }

    ITranscriptUsageReader Usage { get; }

    ITaskSupervisionNoticeWriterStore SupervisionNotices { get; }

    IMergeHelperOutcomeStore MergeHelpers { get; }

    ITranscriptPromptSpanStore PromptSpans { get; }

    ITaskReportTurnStore ReportTurns { get; }

    ICapacityRecoveryStore CapacityRecovery { get; }

    IStageOutcomeStore StageOutcomes { get; }

    IPoolDelegateReleaseStore PoolRelease { get; }

    ILandCompletionFactsStore LandCompletion { get; }

    IDeliverableBundleStore DeliverableBundles { get; }

    IAgentTaskSnapshotReader Snapshots { get; }

    /// <summary>A new default-isolation transaction. An open one is an error, as <c>BeginTransaction</c> was.</summary>
    Task<ITransactionScope> BeginAsync(CancellationToken ct);

    Task SaveAsync(CancellationToken ct);

    /// <summary>The concurrency exception, or null. Any other failure is rethrown.</summary>
    Task<Exception?> SaveCatchingConcurrencyAsync(CancellationToken ct);

    void AddEvent(AgentTaskEvent taskEvent);

    void AddIncident(AgentIncident incident);

    void AddNotification(AgentTaskLandNotification notification);

    void AddStageOutcome(StageOutcome outcome);

    void AddSyncDebt(AgentTaskSyncDebt debt);

    void RemoveEvent(AgentTaskEvent taskEvent);

    void RemoveAgent(Agent agent);

    Task ReloadAsync(object entity, CancellationToken ct);

    void SetRuntimeActionFence(Guid taskId, int attempt, Guid sessionId, DateTime generation);

    void EnsureRuntimeActionFence(Guid taskId, int attempt, Guid sessionId, DateTime generation);

    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct, [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "");

    Task ApplySuccessorFenceAsync(AgentTask task, DateTime now, CancellationToken ct);

    Task<long?> FindActionBoundaryAsync(Guid sessionId, long sequence, CancellationToken ct);

    /// <summary><c>SELECT 1 FROM "AgentTasks" WHERE "Id" = … FOR UPDATE</c> on the caller's transaction.</summary>
    Task LockTaskForUpdateAsync(Guid taskId, CancellationToken ct);

    /// <summary>Lock and compare the tracked task's original revision, status and attempt before saving its end.</summary>
    Task<bool> TryLockSettlementAsync(AgentTask task, CancellationToken ct);

    Task<bool> TryLockQueuedRevisionAsync(Guid taskId, Guid revision, CancellationToken ct);

    Task<int> ClearQueueHoldAsync(Guid messageId, CancellationToken ct);

    Task StampNudgeIsolatedAsync(AgentTask task, Guid? createdId, DateTime now, long? boundarySequence, CancellationToken ct);

    bool HasLocalSyncDebt(Guid taskId, int attempt);

    bool HasTrackedCommittedEvent(Guid taskId);

    IReadOnlyList<StageOutcome> LocalStageOutcomes();

    Task<long?> MaxTurnEndSequenceAtMostAsync(Guid sessionId, long sequence, CancellationToken ct);

    Task<AgentTask?> FindOpenTaskForSessionTrackedAsync(Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindOpenTaskByAttemptTrackedAsync(Guid taskId, int attempt, Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindTaskForSessionTrackedAsync(Guid taskId, Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindTaskTrackedAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> FindOpenTaskTrackedAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> FindTaskUntrackedAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask> FindTaskUntrackedSingleAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> FindTaskUntrackedSingleOrDefaultAsync(Guid taskId, CancellationToken ct);

    Task<AgentTask?> FindBlockedWorktreeTaskTrackedAsync(Guid taskId, CancellationToken ct);

    Task<List<AgentTask>> ListFamilyUntrackedAsync(Guid rootTaskId, CancellationToken ct);

    Task<bool> SessionMatchesGenerationAsync(Guid sessionId, DateTime generation, CancellationToken ct);

    Task<bool> SessionIsStartingOrRunningAsync(Guid sessionId, CancellationToken ct);

    Task<bool> SessionIsLiveAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession> FindSessionUntrackedSingleAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedSingleOrDefaultAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedFirstAsync(Guid sessionId, CancellationToken ct);

    Task<List<ReplyIncidentStamp>> ListUncorrelatedStampsAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IncidentKindExistsAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct);

    Task<ApiErrorRecovery?> LatestQuotaBlockedRecoveryAsync(Guid? sessionId, CancellationToken ct);

    Task<ApiErrorRecovery?> FindRecoveryTrackedAsync(Guid recoveryId, CancellationToken ct);

    Task<ModelAvailabilityHold?> FindHoldUntrackedAsync(Guid holdId, CancellationToken ct);

    Task<CapacityRecoveryWait?> FindCapacityWaitUntrackedAsync(Guid waitId, CancellationToken ct);

    Task<int> CountBlockRoundsAsync(Guid taskId, CancellationToken ct);

    Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<int> CountTranscriptEntriesAsync(Guid sessionId, CancellationToken ct);

    Task<List<AgentTaskEventDto>> ListEventDtosAsync(Guid taskId, CancellationToken ct);

    Task<ReplyLiveQuestion?> FindLiveQuestionAsync(Guid sessionId, CancellationToken ct);

    Task<SessionQueuedMessage?> FindQueuedByConversationKeyAsync(string conversationKey, CancellationToken ct);

    /// <summary>Only a current, uniquely owned standing Grok session without a live task.</summary>
    Task<AgentSession?> FindStandingGrokAsync(Guid sessionId, CancellationToken ct);

    Task<long?> CurrentPromptSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<SessionQueuedMessage?> FindStandingInterruptTrackedAsync(Guid sessionId, string key, CancellationToken ct);

    Task<List<string>> ListStandingInterruptDetailsAsync(Guid sessionId, string prefix, CancellationToken ct);

    Task<SessionQueuedMessage?> LatestBlockedReplyTrackedAsync(Guid taskId, Guid sessionId, string inputPrefix, CancellationToken ct);

    /// <summary>CARD-2719: the session's Pending rows whose conversation key starts with either prefix, oldest first, untracked.</summary>
    Task<List<SessionQueuedMessage>> ListUnconfirmedByKeyPrefixAsync(Guid sessionId, string first, string second, CancellationToken ct);

    /// <summary>CARD-2719: the ids of this task's Refined events.</summary>
    Task<List<Guid>> ListRefinedEventIdsAsync(Guid taskId, CancellationToken ct);

    Task<List<string>> ListRefinedDetailsAsync(Guid taskId, CancellationToken ct);

    /// <summary>The details of this task's Refined events for one start of the session, by their first text.</summary>
    Task<List<string>> ListRefinedDetailsAsync(
        Guid taskId, Guid sessionId, DateTime generation, string prefix, CancellationToken ct);

    /// <summary>A turn ended, or the session was started again, after this transcript record.</summary>
    Task<bool> HasTurnEndAfterAsync(Guid sessionId, long sequence, CancellationToken ct);

    Task<bool> HasWarningContainingAsync(Guid taskId, string needle, CancellationToken ct);

    Task<int> CountPriorCyberPolicyKillsAsync(Guid taskId, long stubSequence, string tag, CancellationToken ct);

    Task<bool> HasApiErrorDeferredSequenceAsync(Guid taskId, string seqNeedle, CancellationToken ct);

    Task<bool> AgentHasChannelAsync(Guid agentId, CancellationToken ct);

    Task<bool> LandRequestRecoversAsync(Guid requestId, CancellationToken ct);

    Task<AgentTaskLandRequest?> FindLandRequestTrackedAsync(Guid requestId, CancellationToken ct);

    /// <summary>CARD-2720: the land request untracked, for reads that span slow git work.</summary>
    Task<AgentTaskLandRequest?> ReadLandRequestAsync(Guid requestId, CancellationToken ct);

    Task<Agent?> FindAgentTrackedAsync(Guid agentId, CancellationToken ct);

    Task<ReplyPersistedTask?> ReadPersistedTaskAsync(Guid taskId, CancellationToken ct);

    Task<bool> CompletionNotificationExistsAsync(Guid id, Guid sourceEventId, CancellationToken ct);

    Task<Guid?> ReadNotificationQueueMessageIdAsync(Guid notificationId, CancellationToken ct);

    Task<List<ReplyRunningScopeRow>> ListRunningScopeCandidatesAsync(Guid exceptTaskId, CancellationToken ct);

    Task<ReplyInterruptBoundary> FindInterruptBoundaryAsync(Guid sessionId, long? sequence, CancellationToken ct);

    Task<TranscriptEntry> FindTurnEndTrackedAsync(Guid sessionId, long sequence, CancellationToken ct);

    Task<List<string>> ListAsyncAgentLaunchIdsAsync(Guid sessionId, long promptSequence, long? cap, CancellationToken ct);

    Task<DateTime?> MaxTranscriptCreatedAfterAsync(Guid sessionId, long promptSequence, CancellationToken ct);

    Task<List<ReplyTurnText>> LoadAssistantTextsAsync(Guid sessionId, long afterSequence, long? beforeSequence, CancellationToken ct);

    Task<StageOutcome?> LatestActiveReviewAsync(Guid stageTaskId, CancellationToken ct);

    Task<StageOutcome?> LatestReviewOutcomeUntrackedAsync(Guid stageTaskId, CancellationToken ct);

    Task<List<StageOutcome>> ListActiveOutcomesForTaskAsync(Guid stageTaskId, CancellationToken ct);

    Task<List<StageOutcome>> ListStageOutcomesTrackedAsync(Guid stageTaskId, OrchestrationStage stage, CancellationToken ct);

    Task<List<StageOutcome>> ListActiveStageOutcomesAsync(Guid stageTaskId, OrchestrationStage stage, CancellationToken ct);

    Task<ReplyNudgeTimes?> ReadNudgeTimesAsync(Guid messageId, CancellationToken ct);

    Task<ReplyQueueStatus?> ReadQueueStatusAsync(Guid messageId, CancellationToken ct);

    Task<List<Guid>> ListPendingWaitNotesAsync(Guid parentSessionId, string waitKey, Guid taskId, CancellationToken ct);

    Task<List<string>> ListReportTokenTextsAsync(Guid sessionId, long? afterSequence, CancellationToken ct);

    Task<List<AgentTaskEvent>> ListCommitRecoveryEventsAsync(Guid taskId, CancellationToken ct);

    Task<bool?> ReadProjectCommitOnSettleAsync(Guid projectId, CancellationToken ct);

    Task<string?> ReadCardIdentifierAsync(Guid cardId, CancellationToken ct);

    Task<List<AgentTaskPark>> ListUnreservedParksAsync(Guid taskId, int attempt, CancellationToken ct);
}
