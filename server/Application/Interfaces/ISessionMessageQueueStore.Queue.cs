using System.Linq.Expressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Session cwd, kind and runner cwd for a spill fit. Null when the session is gone.</summary>
public sealed record SessionSpillContext(string? Cwd, AgentKind AgentKind, string? RunnerCwd);

/// <summary>Desktop cwd and runner cwd. Null when the session is gone.</summary>
public sealed record SessionCwds(string? Cwd, string? RunnerCwd);

/// <summary>StartedAt and kind of a session that must exist.</summary>
public sealed record SessionGenerationKind(DateTime StartedAt, AgentKind AgentKind);

/// <summary>A running session and the runner it is bound to.</summary>
public sealed record RunningSessionBinding(Guid Id, string? RunnerId);

/// <summary>Pending schedule copy, untracked.</summary>
public sealed record SchedulePendingRef(Guid SessionId, Guid MessageId);

/// <summary>One task's status, untracked.</summary>
public sealed record TaskStatusRow(Guid Id, AgentTaskStatus Status);

/// <summary>Parent and root of one task, untracked.</summary>
public sealed record TaskParentRow(Guid? ParentSessionId, Guid RootTaskId);

/// <summary>Quota-suppression facts for one task on a session, untracked.</summary>
public sealed record QuotaTaskRow(Guid Id, AgentTaskStatus Status, AgentTaskFailureCode? FailureCode);

/// <summary>Session start and the bound task attempt. The session may be gone.</summary>
public sealed record DeliveryTargetRow(DateTime? StartedAt, int? Attempt);

public sealed record DeliveryReportPosition(DateTime CreatedAt, Guid Id);

/// <summary>A transcript row that may confirm a typed body. The service classifies it.</summary>
public sealed record TranscriptCandidateRow(string? Text, string Kind);

/// <summary>Card label for a SessionFinished broadcast. Null when the session is gone.</summary>
public sealed record FinishedSessionLabel(Guid? CardId, Guid? BoardId, string? Identifier);

public partial interface ISessionMessageQueueStore
{
    Task<SessionSpillContext?> FindSessionSpillContextAsync(Guid sessionId, CancellationToken ct);

    Task<string?> FindRunnerCwdAsync(Guid sessionId, CancellationToken ct);

    Task<SessionCwds?> FindSessionCwdsAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession> RequireSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<AgentKind?> FindSessionKindOrNullAsync(Guid sessionId, CancellationToken ct);

    Task<bool> SessionIsRunningAsync(Guid sessionId, CancellationToken ct);

    Task<SessionGenerationKind> RequireSessionGenerationKindAsync(Guid sessionId, CancellationToken ct);

    Task<DateTime> RequireSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasManualCompactReceiptAsync(
        Guid sessionId, DateTime generation, long floor, DateTime since, CancellationToken ct);

    Task<bool> PendingSystemActionExistsAsync(Guid sessionId, string runtimeActionKey, CancellationToken ct);

    Task<AgentTaskEvent?> FindTaskInputEventAsync(Guid eventId, Guid taskId, Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindTaskOnSessionUntrackedAsync(Guid taskId, Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindSessionWithRunnerUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<bool> TaskWarningContainsAsync(Guid taskId, string warningKey, CancellationToken ct);

    Task<TaskSupervisionNotice> RequireSupervisionNoticeAsync(Guid id, CancellationToken ct);

    Task<SessionQueuedMessage?> FindQueuedBySupervisionUntrackedAsync(Guid noticeId, CancellationToken ct);

    Task<SessionQueuedMessage?> FindQueuedByIdUntrackedAsync(Guid id, CancellationToken ct);

    Task<SessionQueuedMessage?> FindQueuedByLandNotificationUntrackedAsync(Guid id, CancellationToken ct);

    Task<SessionQueuedMessage?> FindQueuedByInboundUntrackedAsync(Guid id, CancellationToken ct);

    Task<DateTime?> FindDelegationNoteQueuedAtAsync(
        Guid sessionId, Guid sourceTaskId, string contentDigest, bool completion, CancellationToken ct);

    Task<bool> DelegationStampCoversAsync(
        Guid sessionId, Guid sourceTaskId, string contentDigest, bool completion, CancellationToken ct);

    Task<SessionQueuedMessage?> FindByCapacityKeyAsync(string key, CancellationToken ct);

    Task<bool> RuntimeActionKeyExistsAsync(Guid sessionId, string key, CancellationToken ct);

    Task<ReviewThread> RequireReviewThreadAsync(Guid id, CancellationToken ct);

    Task<List<ChannelInbound>> ListChannelInboundsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    Task<SessionQueuedMessage?> FindMessageTrackedAsync(Guid messageId, Guid sessionId, CancellationToken ct);

    Task<QueuedMessageStatus?> FindMessageStatusAsync(Guid id, CancellationToken ct);

    Task<bool> AnyPendingAsync(Guid sessionId, CancellationToken ct);

    Task<int> CountPendingAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListPendingTrackedAsync(Guid sessionId, CancellationToken ct);

    Task<List<SchedulePendingRef>> ListPendingByScheduleAsync(Guid sourceScheduleId, CancellationToken ct);

    Task<List<Guid>> ListAgedEligibleIdsAsync(AgedQueueRowRule rule, DateTime cutoff, Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct);

    Task<int> CancelAgedEligibleAsync(AgedQueueRowRule rule, DateTime cutoff, Guid sessionId, IReadOnlyList<Guid> ids, DateTime now, CancellationToken ct);

    Task<List<Guid>> ListNowCanceledAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListPendingSupervisionCompactsAsync(Guid sessionId, CancellationToken ct);

    Task<SessionRuntimeAction> RequireRuntimeActionAsync(Guid id, CancellationToken ct);

    Task<bool> HasEarlierRuntimeActionAsync(
        Guid sessionId, Guid actionId, int queuePhase, string channelReplyDebt, CancellationToken ct);

    Task<List<Guid>> ListDistinctSessionIdsAsync(Expression<Func<SessionQueuedMessage, bool>> predicate, CancellationToken ct);

    Task<List<Guid>> ListDistinctSessionIdsAmongAsync(
        IReadOnlyCollection<Guid> sessionIds, Expression<Func<SessionQueuedMessage, bool>> predicate, CancellationToken ct);

    Task<List<string>> ListAlwaysOnPersistentSessionIdsAsync(IReadOnlyCollection<string> keys, CancellationToken ct);

    Task<List<RunningSessionBinding>> ListRunningBindingsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    Task<List<Guid>> ListComposerlessUnknownSessionIdsAsync(CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListComposerlessUnknownAsync(Guid sessionId, CancellationToken ct);

    Task<bool> AnyOutstandingSentRefinementAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListOutstandingSentRefinementsAsync(Guid sessionId, CancellationToken ct);

    Task<Guid?> FindMessageSessionIdAsync(Guid messageId, CancellationToken ct);

    /// <summary><c>SELECT set_config('statement_timeout', {milliseconds}, true)</c>.</summary>
    Task SetLocalStatementTimeoutAsync(string milliseconds, CancellationToken ct);

    /// <summary><c>SELECT * FROM "AgentTasks" WHERE "Id" = … FOR UPDATE</c>.</summary>
    Task<AgentTask?> LockAgentTaskForUpdateAsync(Guid taskId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "SessionQueuedMessages" WHERE "Id" = … FOR UPDATE</c>.</summary>
    Task<SessionQueuedMessage?> LockQueuedMessageForUpdateAsync(Guid messageId, CancellationToken ct);

    /// <summary>
    /// <c>UPDATE "SessionQueuedMessages" SET "Body" = …, "HoldUntil" = NULL WHERE "Id" = … AND clock_timestamp() &lt; …</c>.
    /// </summary>
    Task<int> ApplyDistilledBodyAsync(Guid messageId, string body, DateTime deadline, CancellationToken ct);

    Task<bool> IsProfiledCompletionObligationAsync(Guid notificationId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListCanceledTypingAsync(Guid sessionId, DateTime generation, CancellationToken ct);

    Task<bool> AnyUserPromptAboveAsync(Guid sessionId, long floor, CancellationToken ct);

    Task<bool> AnyUserPromptAtOrAfterAsync(Guid sessionId, DateTime confirmFrom, CancellationToken ct);

    Task<List<TaskStatusRow>> ListTaskStatusesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Cancels one dispatched optional-work task. The failure reason is the expiry text.</summary>
    Task<int> CancelDispatchedOptionalWorkAsync(Guid taskId, DateTime completedAt, Guid concurrencyToken, CancellationToken ct);

    Task<List<QuotaTaskRow>> ListSessionQuotaTasksAsync(Guid sessionId, CancellationToken ct);

    Task<string?> LatestRecoveryReasonAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListFreshUnverdictedSentAsync(Guid sessionId, DateTime freshFloor, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListDeliverablePendingAsync(Guid sessionId, bool rulesClosed, CancellationToken ct);

    Task<List<SessionQueuedMessage>> ListTrackedForSessionAsync(
        Guid sessionId, Expression<Func<SessionQueuedMessage, bool>> predicate, bool orderBySequence, CancellationToken ct);

    Task<bool> IsLegacyCheckNoteAsync(Guid notificationId, CancellationToken ct);

    Task<bool> IsUnfrozenCompletionObligationAsync(Guid notificationId, CancellationToken ct);

    Task<TaskParentRow?> FindTaskParentAsync(Guid taskId, CancellationToken ct);

    Task<bool> HasObsoleteEndsAsync(Guid[] notificationIds, CancellationToken ct);

    /// <summary>Null if another server already moved, retired or attempted a member of this first attempt.</summary>
    Task<List<AgentTaskLandNotification>?> LockObsoleteEndsAsync(Guid sessionId, Guid[] rowIds,
        Guid[] taskIds, Guid[] notificationIds, CancellationToken ct);

    Task<List<AgentTaskLandNotification>> ListCompletionNotificationsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Sets CompletionDeliveryJson only where it is still null.</summary>
    Task<int> SetCompletionDeliveryIfNullAsync(Guid notificationId, string json, CancellationToken ct);

    Task<List<string?>> ListUserPromptTextsAsync(
        Guid sessionId, long? afterSequence, DateTime? timestampFrom, CancellationToken ct);

    void UnionLateConfirmedChannelIds(Guid sessionId, IEnumerable<Guid> ids);

    Task<bool> HasIncidentSinceAsync(
        Guid sessionId, string failureReason, DateTime since, CancellationToken ct, DateTime? until = null);
    Task<bool> HasAlertSinceAsync(string dedupKey, DateTime since, CancellationToken ct);

    Task<AgentSession?> FindSessionTrackedAsync(Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindLatestDispatchedTaskAsync(Guid sessionId, CancellationToken ct);

    Task<bool> AgentExistsAsync(Guid agentId, CancellationToken ct);

    Task<List<AuditRecord>> ListPendingDeliveryReportsAsync(DeliveryReportPosition? after, int limit, CancellationToken ct);

    Task<bool> HasIncidentKindAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct);

    Task<DateTime?> LatestIncidentCreatedAtAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct);

    Task<bool> AgentHasChatChannelAsync(Guid agentId, CancellationToken ct);

    Task<List<string>> ListIncidentFailureReasonsAsync(
        Guid? agentId, Guid sessionId, AgentIncidentKind kind, CancellationToken ct);

    Task<bool> HasIncidentKindSinceAsync(Guid sessionId, AgentIncidentKind kind, DateTime since, CancellationToken ct);

    Task<bool> AnyRulesRefreshAmongAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    Task<string?> FindSpecialistPolicyByBodyAsync(Guid sessionId, string body, CancellationToken ct);

    Task<bool> BodyHasSpecialistPolicyAsync(Guid sessionId, string body, CancellationToken ct);

    Task<bool> BodyIsChannelAsync(Guid sessionId, string body, CancellationToken ct);

    Task<List<TranscriptCandidateRow>> ListConfirmCandidatesAsync(
        Guid sessionId, long afterSequence, bool userPromptOnly, CancellationToken ct);

    Task<List<TranscriptCandidateRow>> ListUnobservableConfirmCandidatesAsync(
        Guid sessionId, DateTime confirmFrom, bool userPromptOnly, CancellationToken ct);

    Task<RunnerTaskLaunch?> FindTaskLaunchAsync(Guid taskId, Guid sessionId, CancellationToken ct);

    Task<DeliveryTargetRow> FindDeliveryTargetAsync(Guid sessionId, Guid taskId, CancellationToken ct);

    Task<CapacityRecoveryWait?> FindCapacityWaitAsync(Guid id, CancellationToken ct);

    Task<CapacityRecoveryWait?> FindOpenCapacityWaitAsync(Guid sessionId, CancellationToken ct);

    Task<CapacityRecoveryProviderState?> FindProviderStateAsync(AgentKind kind, CancellationToken ct);

    Task<List<CapacityRecoveryWait>> ListActiveWaitsByActionKeysAsync(IReadOnlyCollection<string> actionKeys, CancellationToken ct);

    Task<List<QueuedMessageDto>> ListQueueCandidatesAsync(
        Guid sessionId, long since, int take, int maxAttempts, CancellationToken ct);

    Task<List<ParkedRow>> ListParkedRowsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>The next prompts of the transcript, in order.</summary>
    Task<List<PromptRow>> ListPromptsAfterAsync(Guid sessionId, long afterSequence, int take, CancellationToken ct);

    /// <summary>The other messages of the session, whatever became of them, that begin with this word.</summary>
    Task<List<string>> ListOtherBodiesAsync(Guid sessionId, Guid exceptId, string firstWord, CancellationToken ct);

    Task<FinishedSessionLabel?> FindFinishedLabelAsync(Guid sessionId, CancellationToken ct);
}

public sealed record PromptRow(long Sequence, string? Text, DateTime? Timestamp);

/// <summary>What the database knows of a parked row, for its text.</summary>
public sealed record ParkedRow(Guid Id, Guid SessionId, DeliveryVerdict? Verdict, SessionStatus Session);
