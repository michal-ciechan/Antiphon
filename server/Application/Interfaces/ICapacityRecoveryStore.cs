using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A wait's id and execution kind, read untracked for a discovery pass.</summary>
public sealed record CapacityWaitKindRow(Guid Id, AgentKind ExecutionKind);

/// <summary>An unfinished queue wait joined to its selected (canceled or parked) message, read untracked.</summary>
public sealed record CapacityObsoleteSelectionRow(
    Guid Id,
    int Version,
    string ActionKey,
    AgentKind ExecutionKind,
    Guid MessageId,
    Guid MessageSessionId,
    Guid? WaitSessionId,
    DateTime BlockedAt,
    string ConsumerKey);

/// <summary>An unfinished StandingStart wait with no independent consumer, read untracked.</summary>
public sealed record CapacityStandingWaitRow(
    Guid Id,
    int Version,
    string ActionKey,
    AgentKind ExecutionKind,
    Guid? AgentId,
    string ConsumerKey,
    DateTime BlockedAt,
    Guid? SessionId,
    DateTime? SessionStartedAt);

/// <summary>A standing agent's persistent-session pointer.</summary>
public sealed record CapacityStandingAgentRow(Guid Id, string? PersistentSessionId);

/// <summary>A pointed-to session's generation and last capacity action key.</summary>
public sealed record CapacityStandingSessionRow(Guid Id, DateTime StartedAt, string? CapacityRecoveryActionKey);

/// <summary>The two maintenance columns of a deliverable queued message.</summary>
public sealed record CapacityQueueDemandRow(Guid? DeferredFromRunAttemptId, DateTime? MaintenanceAcceptedStartedAt);

/// <summary>A selected message's status and origin.</summary>
public sealed record CapacitySelectedMessageRow(QueuedMessageStatus Status, QueuedMessageOrigin Origin);

/// <summary>
/// CARD-1729 Phase 9, round (d): every read, add, lock and set-based write behind <c>CapacityRecoveryService</c>, on one
/// context. The singleton resolves one store per scope it opens; a caller that holds a context passes a store over it,
/// and <see cref="Work"/> is that context's unit of work (its transaction, saves and discards). Reads are tracked unless
/// they say otherwise. The advisory locks, the <c>FOR UPDATE NOWAIT</c> row locks and the compare-and-set updates stay
/// raw SQL or <c>ExecuteUpdate</c> here, byte for byte as the service issued them.
/// </summary>
public interface ICapacityRecoveryStore
{
    /// <summary>The advisory-lock key of the counted-task slot claim (a SQL literal).</summary>
    public const string CountedTaskLockKey = "antiphon.capacity.counted-tasks";

    /// <summary>The consumer key of the compatibility cursor row (a SQL literal).</summary>
    public const string CompatibilityCursorKey = "card-0412-compatibility";

    IUnitOfWork Work { get; }

    /// <summary>The standing-session ownership reads on the same context.</summary>
    IStandingSessionOwnershipStore StandingOwnership { get; }

    // Locks.

    /// <summary>Lock the task and any runtime action fence before superseding waits under a provider lock.</summary>
    Task LockSupersedeRowsAsync(Guid taskId, CancellationToken ct);

    /// <summary><c>pg_advisory_xact_lock</c> on the kind's provider key. Needs the caller's transaction.</summary>
    Task TakeProviderLockAsync(AgentKind kind, CancellationToken ct);

    /// <summary><c>pg_try_advisory_xact_lock</c> on the kind's provider key; false when another transaction holds it.</summary>
    Task<bool> TryTakeProviderLockAsync(AgentKind kind, CancellationToken ct);

    /// <summary><c>pg_advisory_xact_lock</c> on <see cref="CountedTaskLockKey"/>.</summary>
    Task TakeCountedTaskLockAsync(CancellationToken ct);

    /// <summary><c>FOR UPDATE NOWAIT</c> on the queued message; false when it is locked.</summary>
    Task<bool> TryLockMessageNoWaitAsync(Guid messageId, CancellationToken ct);

    /// <summary><c>FOR UPDATE NOWAIT</c> on an AgentSessions or Agents row; false when it is locked.</summary>
    Task<bool> TryLockRowNoWaitAsync(string table, Guid id, CancellationToken ct);

    /// <summary>Whether <paramref name="ex"/> (or an inner exception) is Postgres lock_not_available (55P03).</summary>
    bool IsLockNotAvailable(Exception ex);

    /// <summary>Whether <paramref name="ex"/> is a failed save (a DbUpdateException).</summary>
    bool IsSaveFailure(Exception ex);

    // Tracking.

    /// <summary>Whether the context holds an added, modified or deleted task, agent or session.</summary>
    bool HasDirtyLaunchRows();

    /// <summary>Re-reads a tracked entity's values from the database.</summary>
    Task ReloadAsync(object entity, CancellationToken ct);

    /// <summary>Stops tracking a tracked entity.</summary>
    void Detach(object entity);

    // Provider state.

    Task<CapacityRecoveryProviderState?> FindProviderStateAsync(AgentKind kind, CancellationToken ct);

    Task<CapacityRecoveryProviderState?> FindProviderStateGrantingAsync(Guid waitId, CancellationToken ct);

    void AddProviderState(CapacityRecoveryProviderState state);

    // Waits.

    Task<CapacityRecoveryWait?> FindWaitAsync(Guid waitId, CancellationToken ct);

    Task<CapacityRecoveryWait?> FindWaitUntrackedAsync(Guid waitId, CancellationToken ct);

    /// <summary>The unfinished wait with this consumer key, or null.</summary>
    Task<CapacityRecoveryWait?> FindUnfinishedByConsumerKeyAsync(string consumerKey, CancellationToken ct);

    /// <summary>The single unfinished wait with this consumer key (throws as SingleAsync does).</summary>
    Task<CapacityRecoveryWait> SingleUnfinishedByConsumerKeyAsync(string consumerKey, CancellationToken ct);

    /// <summary>The unfinished wait bound to the session, or null.</summary>
    Task<CapacityRecoveryWait?> FindUnfinishedBySessionAsync(Guid sessionId, CancellationToken ct);

    Task<CapacityRecoveryWait?> FindCompatibilityCursorAsync(CancellationToken ct);

    void AddWait(CapacityRecoveryWait wait);

    /// <summary>
    /// The grant candidates of one kind whose queue demand allows a grant (Ready, ActionPending or a revalidation),
    /// in re-arm due time, BlockedAt and id order, at most <paramref name="batch"/>.
    /// </summary>
    Task<List<CapacityRecoveryWait>> ListGrantCandidatesAsync(
        AgentKind kind, DateTime now, int cap, int batch, CancellationToken ct);

    /// <summary>The agent's unfinished waits of the kind (by agent id or <paramref name="key"/>).</summary>
    Task<List<CapacityRecoveryWait>> ListUnfinishedAgentWaitsAsync(
        Guid agentId, string key, AgentKind kind, CancellationToken ct);

    /// <summary>The task's unfinished waits of the kind (by task id or <paramref name="key"/>), the claim-release shape.</summary>
    Task<List<CapacityRecoveryWait>> ListUnfinishedTaskWaitsAsync(
        Guid taskId, string key, AgentKind kind, CancellationToken ct);

    /// <summary>The distinct execution kinds of the task's waits (by task id or <paramref name="key"/>), untracked, ascending.</summary>
    Task<List<AgentKind>> ListTaskWaitKindsAsync(Guid taskId, string key, CancellationToken ct);

    /// <summary>The task's unfinished waits of the kind, the supersede shape (the task match first, then unfinished).</summary>
    Task<List<CapacityRecoveryWait>> ListSupersedableTaskWaitsAsync(
        Guid taskId, string key, AgentKind kind, CancellationToken ct);

    /// <summary>The task's Admitted wait of the kind (by task id or <paramref name="key"/>), or null.</summary>
    Task<CapacityRecoveryWait?> FindAdmittedTaskWaitAsync(Guid taskId, string key, AgentKind kind, CancellationToken ct);

    /// <summary>Unfinished waits whose session or task owner ended or vanished, untracked, BlockedAt then id order.</summary>
    Task<List<CapacityWaitKindRow>> ListOrphanCandidatesAsync(int batch, CancellationToken ct);

    /// <summary>The waits among <paramref name="ids"/> that are still orphaned, tracked.</summary>
    Task<List<CapacityRecoveryWait>> ListOrphanedWaitsAsync(List<Guid> ids, CancellationToken ct);

    /// <summary>The live-session owner of an orphan candidate (by session id or session key), untracked.</summary>
    Task<AgentSession?> FindOrphanSessionAsync(CapacityRecoveryWait wait, CancellationToken ct);

    /// <summary>The task owner of an orphan candidate (by task id or task key), untracked.</summary>
    Task<AgentTask?> FindOrphanTaskAsync(CapacityRecoveryWait wait, CancellationToken ct);

    /// <summary>Admitted waits not awaiting revalidation last updated at or before the cutoff, untracked, oldest first.</summary>
    Task<List<CapacityWaitKindRow>> ListStalledAdmissionsAsync(DateTime cutoff, int batch, CancellationToken ct);

    // Holds.

    /// <summary>Cleared holds with a pending, unconsumed release, tracked, id order.</summary>
    Task<List<ModelAvailabilityHold>> ListPendingReleasesAsync(int batch, CancellationToken ct);

    /// <summary>The unacknowledged links of the holds, tracked, wait then hold order.</summary>
    Task<List<CapacityRecoveryWaitHold>> ListUnacknowledgedLinksAsync(List<Guid> holdIds, int batch, CancellationToken ct);

    Task<int> CountUnacknowledgedLinksAsync(Guid holdId, CancellationToken ct);

    Task<CapacityRecoveryWaitHold?> FindLinkAsync(Guid waitId, Guid holdId, CancellationToken ct);

    void AddLink(CapacityRecoveryWaitHold link);

    Task<ModelAvailabilityHold?> FindHoldAsync(Guid holdId, CancellationToken ct);

    // Queue messages.

    Task<SessionQueuedMessage?> FindMessageAsync(Guid messageId, CancellationToken ct);

    Task<SessionQueuedMessage?> FindMessageUntrackedAsync(Guid messageId, CancellationToken ct);

    /// <summary>Another message already stamped with the action key, tracked, or null.</summary>
    Task<SessionQueuedMessage?> FindOtherMessageWithActionKeyAsync(string actionKey, Guid messageId, CancellationToken ct);

    /// <summary>The messages stamped with the action key, tracked.</summary>
    Task<List<SessionQueuedMessage>> ListMessagesWithActionKeyAsync(string actionKey, CancellationToken ct);

    /// <summary>Whether the wait's selected message is still attached and canceled or parked at the attempt cap.</summary>
    Task<bool> SelectedMessageIsObsoleteAsync(Guid selected, Guid? sessionId, CapacityRecoveryWait wait, int cap, CancellationToken ct);

    /// <summary>The selected message's status and origin, or null when it is gone.</summary>
    Task<CapacitySelectedMessageRow?> FindSelectedMessageAsync(Guid selected, CancellationToken ct);

    /// <summary>The session's pending, due, deliverable channel or scheduled messages for the wait.</summary>
    Task<List<CapacityQueueDemandRow>> ListDeliverableDemandAsync(
        Guid sessionId, CapacityRecoveryWait wait, DateTime now, int cap, CancellationToken ct);

    /// <summary>
    /// Clears the capacity selection columns on the obsolete message (one compare-and-set UPDATE); the number of rows
    /// changed.
    /// </summary>
    Task<int> ClearObsoleteMessageSelectionAsync(
        Guid messageId, Guid waitId, string actionKey, Guid sessionId, int cap, CancellationToken ct);

    // Set-based wait writes (compare-and-set on version, action key and state).

    /// <summary>Detaches the obsolete selection and advances the wait's action; the number of rows changed.</summary>
    Task<int> FinishObsoleteSelectionAsync(
        CapacityRecoveryWait wait, int version, string actionKey, Guid messageId, int nextOrdinal, string nextKey,
        DateTime now, CapacityRecoveryWaitState nextState, string reason, DateTime? due, CancellationToken ct);

    /// <summary>Supersedes a replaced standing consumer's wait; the number of rows changed.</summary>
    Task<int> SupersedeStandingWaitAsync(
        CapacityRecoveryWait wait, int version, string actionKey, DateTime now, CancellationToken ct);

    /// <summary>Returns a grant candidate whose queue demand was lost to Ready; the number of rows changed.</summary>
    Task<int> MarkQueueDemandLostAsync(CapacityRecoveryWait wait, DateTime now, CancellationToken ct);

    // Discovery for the obsolete-consumer passes.

    Task<List<CapacityObsoleteSelectionRow>> ListObsoleteQueueSelectionsAsync(int batch, int cap, CancellationToken ct);

    Task<List<CapacityStandingWaitRow>> ListStandingStartWaitsAsync(CancellationToken ct);

    Task<List<CapacityStandingAgentRow>> ListStandingAgentPointersAsync(HashSet<Guid> agentIds, CancellationToken ct);

    Task<Dictionary<Guid, CapacityStandingSessionRow>> ListStandingSessionsAsync(
        Dictionary<Guid, Guid> pointers, CancellationToken ct);

    // Owners.

    Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct);

    Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session, untracked (throws as FirstAsync does when it is missing).</summary>
    Task<AgentSession> GetSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    Task<DateTime> GetSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    Task<AgentTask?> FindTaskUntrackedAsync(Guid taskId, CancellationToken ct);

    /// <summary>Whether the task is Queued, or Working with its capacity wait retained.</summary>
    Task<bool> HasRedeemableTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>Local (runner-less) Dispatched or Working non-specialist tasks that do not retain a capacity wait.</summary>
    Task<int> CountActiveLocalTasksAsync(CancellationToken ct);

    // Compatibility pass.

    Task<List<string>> ListCompatibilitySessionKeysAsync(CancellationToken ct);

    Task<List<string>> ListCompatibilityTaskKeysAsync(CancellationToken ct);

    Task<List<string>> ListCompatibilityAgentKeysAsync(CancellationToken ct);

    /// <summary>The session's latest paused, parked or unresolved Wall recovery, untracked, or null.</summary>
    Task<ApiErrorRecovery?> FindCompatibilityWallAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether the session has a Held pending channel or scheduled message.</summary>
    Task<bool> HasHeldQueueAsync(Guid sessionId, CancellationToken ct);

    // Incidents.

    /// <summary>Whether a CapacityRecovery incident with this message already exists for the wait's session and agent.</summary>
    Task<bool> HasLifecycleIncidentAsync(string message, CapacityRecoveryWait wait, CancellationToken ct);

    void AddIncident(AgentIncident incident);
}
