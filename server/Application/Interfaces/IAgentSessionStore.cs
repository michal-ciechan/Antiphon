using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>The reviewer brief a ready session may still owe. Untracked.</summary>
public sealed record ReviewerBriefRow(Guid TaskId, int Attempt, DateTime DispatchedAt);

/// <summary>Cwd and kind of one session. Untracked.</summary>
public sealed record SessionCwdKind(string? Cwd, AgentKind Kind);

/// <summary>Board id of a card, for the session-exit notification. Untracked.</summary>
public sealed record CardBoardRef(Guid BoardId, Guid Id);

/// <summary>The failed launch row a readiness fullness note may enrich. Untracked.</summary>
public sealed record ReadinessFailureSnapshot(Guid Id, string? EffectiveModelId, AgentKind Kind);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentSessionService</c> reads and writes. The caller's store is the scoped
/// context. <see cref="CreateIsolated"/> is a new context with the same options, so a kill's saves cannot commit the
/// caller's uncommitted entities. The launch-failure locks are
/// <c>SELECT * FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE</c> then
/// <c>SELECT * FROM "Agents" WHERE "Id" = {id} FOR NO KEY UPDATE</c>. The direct-resume and terminal-card lock is
/// <c>SELECT 1 FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE</c>. The direct-resume running stamp is the
/// conditional <c>ExecuteUpdate</c> of a Starting row. Re-exported stores are built on this same context.
/// </summary>
public interface IAgentSessionStore : IAsyncDisposable
{
    /// <summary>Whether this context already has a transaction.</summary>
    bool InTransaction { get; }

    /// <summary>Whether this context or an ambient transaction is open. Readiness enrichment skips both.</summary>
    bool HasAmbientOrContextTransaction { get; }

    IHerdrLaneStore Herdr { get; }

    IGrokRulesStore GrokRules { get; }

    IUnitOfWork UnitOfWork { get; }

    IRunnerSlotStore RunnerSlots { get; }

    IStandingSpecialistSeatPolicyStore SpecialistSeatPolicy { get; }

    IStandingContinuityStore StandingContinuity { get; }

    IProviderSignInIncidentStore ProviderSignInIncidents { get; }

    ISessionContextUsageStore SessionContextUsage { get; }

    ITaskWorkspaceContextStore TaskWorkspaceContexts { get; }

    IRowLocks RowLocks { get; }

    /// <summary>
    /// A store over a new context with the same options. Disposing it disposes that context only.
    /// </summary>
    IAgentSessionStore CreateIsolated();

    /// <summary>
    /// Opens a transaction when none is open. Null when one is already open, the
    /// <c>CurrentTransaction is null ? Begin : null</c> pattern. Null isolation (provider default).
    /// </summary>
    Task<ITransactionScope?> BeginIfNoneAsync(CancellationToken ct);

    /// <summary>Opens a transaction. An open one is an error, as <c>BeginTransaction</c> was.</summary>
    Task<ITransactionScope> BeginAsync(CancellationToken ct);

    Task SaveAsync(CancellationToken ct);

    /// <summary>Commits tracked changes with no caller token, as the cleanup saves did.</summary>
    Task SaveAsync();

    void AddRunAttempt(RunAttempt attempt);

    void AddSession(AgentSession session);

    void AddWorktree(Worktree worktree);

    void AddTaskEvent(AgentTaskEvent taskEvent);

    void Detach(object entity);

    Task ReloadAsync(object entity, CancellationToken ct);

    /// <summary>Reloads the tracked instance. False when the entry is detached afterwards.</summary>
    Task<bool> ReloadStillTrackedAsync(object entity, CancellationToken ct);

    /// <summary>
    /// Sets the tracked session's status and last-seen original values to Running, so the bulk update is not
    /// written again.
    /// </summary>
    void AdoptRunningStamp(AgentSession session, DateTime runningAt);

    /// <summary>
    /// Reloads a tracked session and any tracked open attempts of that session after an isolated kill. A reload
    /// failure detaches the entry and calls <paramref name="onDetach"/>.
    /// </summary>
    Task SyncTrackedAfterIsolatedKillAsync(Guid sessionId, Action<string, Exception> onDetach, CancellationToken ct);

    Task<bool> HasOtherActiveCardSessionAsync(Guid cardId, Guid? exceptSessionId, CancellationToken ct);

    Task<int> NextAttemptNumberAsync(Guid cardId, CancellationToken ct);

    Task<Card?> LoadCardAsync(Guid cardId, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session, tracked. Throws when the row is missing or duplicated, as <c>Single</c> did.</summary>
    Task<AgentSession> RequireSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session, untracked. Throws when the row is missing or duplicated, as <c>Single</c> did.</summary>
    Task<AgentSession> RequireSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session with its card and worktree, tracked.</summary>
    Task<AgentSession?> FindSessionWithCardAndWorktreeAsync(Guid sessionId, CancellationToken ct);

    Task<AgentSession?> FindPreclaimedSessionAsync(Guid sessionId, Guid cardId, CancellationToken ct);

    Task<bool> SessionExistsAsync(Guid sessionId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE</c>, untracked. Throws when the row is missing.</summary>
    Task LockSessionForUpdateAsync(Guid sessionId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "Agents" WHERE "Id" = {id} FOR NO KEY UPDATE</c>, untracked.</summary>
    Task<Agent?> LockAgentForNoKeyUpdateAsync(Guid agentId, CancellationToken ct);

    /// <summary><c>SELECT 1 FROM "AgentSessions" WHERE "Id" = {id} FOR UPDATE</c>.</summary>
    Task LockSessionRowAsync(Guid sessionId, CancellationToken ct);

    Task<Agent?> FindAgentTrackedAsync(Guid agentId, CancellationToken ct);

    Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent, untracked. Throws when two rows exist, as <c>SingleOrDefault</c> did.</summary>
    Task<Agent?> FindAgentSingleUntrackedAsync(Guid agentId, CancellationToken ct);

    Agent? FindAgentUntracked(Guid agentId);

    Agent? FindAgentByPersistentSessionUntracked(string persistentSessionId);

    Task<Agent?> FindAgentByPersistentSessionTrackedAsync(string persistentSessionId, CancellationToken ct);

    Task<Agent?> FindAgentByPersistentSessionUntrackedAsync(string persistentSessionId, CancellationToken ct);

    Task<SessionBackend?> ReadAssignedBackendAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// Whether the agent is a Check seat or still carries <paramref name="checkInterpreterSlug"/>.
    /// The slug is <c>CheckInterpreterProvisioner.Slug</c>, the same value <c>SeatOrSlug</c> binds.
    /// </summary>
    Task<bool> IsCheckSeatAsync(Guid agentId, string checkInterpreterSlug, CancellationToken ct);

    Task<Guid> AgentIdByPersistentSessionAsync(string persistentSessionId, CancellationToken ct);

    Task<Guid?> LatestDispatchedAgentIdAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IsStandingPersistentOwnerAsync(Guid agentId, string persistentSessionId, CancellationToken ct);

    Task<bool> AgentHasChatChannelAsync(Guid agentId, CancellationToken ct);

    Task<Guid?> CardAssignedAgentIdAsync(Guid cardId, CancellationToken ct);

    Task<Guid?> AssignedAgentForCardSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session, untracked. Throws when two rows exist, as <c>SingleOrDefault</c> did.</summary>
    Task<AgentSession?> FindSessionSingleUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IsCurrentGenerationStatusAsync(Guid sessionId, DateTime generation, SessionStatus status, CancellationToken ct);

    /// <summary>Sets Status and LastSeenAt when the row is still Starting at <paramref name="generation"/>.</summary>
    Task<int> MarkStartingSessionRunningAsync(Guid sessionId, DateTime generation, DateTime runningAt, CancellationToken ct);

    Task<int> RecordDirectResumeCancellationAsync(Guid sessionId, Guid cardId, DateTime generation, DateTime now, CancellationToken ct);

    Task<bool> CompleteDirectResumeCancellationAsync(Guid sessionId, Guid? cardId, DateTime generation, DateTime now, CancellationToken ct);

    Task<ReviewerBriefRow?> LatestReviewerBriefAsync(Guid sessionId, CancellationToken ct);

    Task<AgentTask?> LatestDispatchedTaskAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasDispatchedTaskAsync(Guid sessionId, CancellationToken ct);

    Task<List<SessionQueuedMessage>> RelatedDelegationMessagesAsync(Guid sessionId, Guid taskId, string marker, CancellationToken ct);

    Task<bool> TranscriptContainsUserPromptMarkerAsync(Guid sessionId, string marker, DateTime? dispatchedAt, CancellationToken ct);

    Task<bool> HasDispatchPromptAsync(Guid sessionId, DateTime? since, CancellationToken ct);

    ITranscriptPromptSpanStore PromptSpans { get; }

    Task<bool> HasSingleManualBoundaryAsync(Guid sessionId, DateTime since, long floor, CancellationToken ct);

    Task<List<SessionQueuedMessage>> DelegationRowsSinceAsync(Guid sessionId, Guid taskId, DateTime since, CancellationToken ct);

    Task<List<RunAttempt>> OpenAttemptsAsync(Guid sessionId, CancellationToken ct);

    Task<RunAttempt?> LatestOpenAttemptAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasIncidentAsync(Guid sessionId, AgentIncidentKind kind, CancellationToken ct);

    Task<SessionCwdKind?> ReadSessionCwdKindAsync(Guid sessionId, CancellationToken ct);

    Task<long?> MaxTranscriptSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<List<string?>> BootConfirmCandidatesAsync(Guid sessionId, long floor, DateTime confirmFrom, CancellationToken ct);

    Task<long> ReadLaunchPromptCeilingAsync(Guid sessionId, CancellationToken ct);

    /// <summary>CARD-2694: the opening prompt sequence of the turn the newest restart boundary interrupted, or null.</summary>
    Task<long?> FindInterruptedPromptSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<CardBoardRef?> FindCardBoardAsync(Guid cardId, CancellationToken ct);

    Task<IReadOnlyList<TranscriptEntryDto>> TranscriptSinceAsync(Guid sessionId, long since, CancellationToken ct);

    /// <summary>
    /// At most <paramref name="last"/> lines, the newest ones before <paramref name="before"/> (null: the newest of all), in
    /// order. When older ones are left, the page starts at its first prompt, so that no turn is cut, unless it has none.
    /// </summary>
    Task<(IReadOnlyList<TranscriptEntryDto> Entries, bool HasEarlier)> TranscriptPageAsync(
        Guid sessionId, long? before, int last, CancellationToken ct);

    Task<bool> HasLandingTaskAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasVerificationExecutionAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "");

    Task<bool> BlocksGenericLaunchResumeAsync(Guid sessionId, DateTime startedAt, CancellationToken ct);

    Task<SessionQueuedMessage?> FindQueuedMessageUntrackedAsync(Guid messageId, CancellationToken ct);

    Task<SessionQueuedMessage> RequireDeferredMessageAsync(Guid attemptId, CancellationToken ct);

    /// <summary>
    /// Inserts the deferred original-work row unless one already exists for the attempt. A <c>DbUpdateException</c>
    /// (the unique deferred-work constraint) is swallowed.
    /// </summary>
    Task TryReserveDeferredOriginalWorkAsync(Guid sessionId, Guid attemptId, string prompt, DateTime generation, TimeProvider clock, CancellationToken ct);

    Task<bool> HasAnyQueuedMessageAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasUnsettledChannelMessageAsync(Guid sessionId, CancellationToken ct);

    Task<Worktree?> FindWorktreeUntrackedAsync(Guid worktreeId, CancellationToken ct);

    Task<AgentTask?> LatestAdmissionTaskAsync(Guid sessionId, Guid? cardId, string? fallbackPath, CancellationToken ct);

    Task<int> MarkTerminalGenerationStoppingAsync(Guid cardId, Guid sessionId, Guid claimToken, SessionStatus ownerStatus, DateTime generation, DateTime observedAt, CancellationToken ct);

    Task<AgentSession?> LockTerminalGenerationAsync(Guid sessionId, Guid cardId, DateTime generation, CancellationToken ct);

    Task<int> ReleaseTerminalCardClaimAsync(Guid cardId, Guid sessionId, Guid claimToken, DateTime observedAt, CancellationToken ct);

    Task<ReadinessFailureSnapshot?> ReadNotReadyFailureAsync(Guid sessionId, DateTime generation, string failureReason, CancellationToken ct);

    Task<int> ReplaceNotReadyReasonAsync(Guid sessionId, DateTime generation, string failureReason, string enrichedReason, CancellationToken ct);
}
