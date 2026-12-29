using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentControlService</c> reads and writes on the caller's context.
/// Tracked reads are the ones the service mutates and saves through the scope's unit of work. The row locks and the
/// lost-commit reread use the same SQL the service used when it held the context.
/// </summary>
public interface IAgentControlStore
{
    /// <summary>The agent row, untracked. False when it is missing.</summary>
    Task<bool> AgentExistsAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent row, untracked.</summary>
    Task<Agent?> FindAgentUntrackedAsync(Guid agentId, CancellationToken ct);

    /// <summary>The persistent-session pointer, untracked. Throws when the agent is missing.</summary>
    Task<string?> ReadPersistentSessionIdAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// <c>SELECT * FROM "Agents" WHERE "Id" = @id FOR UPDATE</c>, tracked. Null when the row is missing.
    /// </summary>
    Task<Agent?> LockAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// <c>SELECT * FROM "Agents" WHERE "Id" = @id FOR UPDATE</c>, untracked. The result is the lock.
    /// </summary>
    Task LockAgentUntrackedAsync(Guid agentId, CancellationToken ct);

    /// <summary>Dispatched or working assignments on the old conversation, ordered by task ID.</summary>
    Task<List<Guid>> ListInFlightTaskIdsAsync(Guid agentId, Guid sessionId, CancellationToken ct);

    /// <summary>
    /// <c>SELECT * FROM "AgentSessions" WHERE "Id" = @id FOR UPDATE</c>, untracked. The result is the lock.
    /// </summary>
    Task LockSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The lost-commit reread: <c>SELECT "Id" FROM "Agents" WHERE "Id" = @id FOR UPDATE</c> on the current
    /// transaction, with the caller's command timeout (below 1 means 120), then the pointer and the session's
    /// started-at. Null when the agent row is gone.
    /// </summary>
    Task<LostCommitObservation?> ObserveLostCommitAsync(
        Guid agentId, Guid sessionId, int timeoutSeconds, CancellationToken ct);

    Task ReloadAsync(object entity, CancellationToken ct);

    /// <summary>True when the context added <paramref name="entity"/> and has not saved it.</summary>
    bool IsAdded(object entity);

    /// <summary>Bound channels, oldest provider then title, untracked. A blank title uses the external id.</summary>
    Task<List<BoundChannelRow>> ListBoundChannelsAsync(Guid agentId, CancellationToken ct);

    Task<CheckCompactionRecovery?> FindCompactionUntrackedAsync(Guid episodeId, CancellationToken ct);

    /// <summary>The episode, untracked. Throws when it is missing, as <c>FirstAsync</c> did.</summary>
    Task<CheckCompactionRecovery> RequireCompactionUntrackedAsync(Guid episodeId, CancellationToken ct);

    /// <summary>The episode, tracked.</summary>
    Task<CheckCompactionRecovery?> FindCompactionAsync(Guid episodeId, CancellationToken ct);

    /// <summary>The session, tracked.</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session, untracked.</summary>
    Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session, untracked. Throws when it is missing.</summary>
    Task<AgentSession> RequireSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's started-at, untracked. Null when the row is missing.</summary>
    Task<DateTime?> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// CARD-2787: the agent's newest 200 conversations on remote runners with no recorded end, whatever their status,
    /// and always the one its pointer names: no exit code, no signal, no <c>SessionEndProof.Runner</c>. Untracked.
    /// </summary>
    Task<List<EarlierSession>> ListRemoteSessionsWithoutEndAsync(Guid agentId, Guid? pointer, CancellationToken ct);

    /// <summary>
    /// The stored state of a retired runner, or null. The directory's copy knows configured runners only. Untracked.
    /// </summary>
    Task<SessionRunnerState?> FindRetiredRunnerAsync(string runnerId, CancellationToken ct);

    Task<bool> HasLiveSessionAsync(Guid sessionId, SessionStatus[] statuses, CancellationToken ct);

    /// <summary>The open capacity wait for the agent or its <c>agent:{id:N}</c> consumer, untracked.</summary>
    Task<CapacityRecoveryWait?> FindOpenCapacityWaitAsync(Guid agentId, CancellationToken ct);

    /// <summary>The provider row for the kind, untracked.</summary>
    Task<CapacityRecoveryProviderState?> FindProviderUntrackedAsync(AgentKind kind, CancellationToken ct);

    /// <summary>True while the agent's compaction episode is unresolved. The admission query is unchanged.</summary>
    Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// In-flight tasks on <paramref name="sessionIds"/>, or, when <paramref name="includeAgentRows"/> is set, any
    /// in-flight task of the agent. The predicate is the service's switch check.
    /// </summary>
    Task<bool> HasInFlightWorkAsync(
        Guid agentId, Guid[] sessionIds, bool includeAgentRows, CancellationToken ct);

    /// <summary>Pending rows with no rules-refresh key, oldest first, tracked.</summary>
    Task<List<SessionQueuedMessage>> ListPendingSwitchMessagesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Sent rows with no verdict and at least one attempt, oldest first.</summary>
    Task<List<Guid>> ListUnresolvedSentIdsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The highest sequence on the session, or 0 when it has no rows.</summary>
    Task<long> MaxMessageSequenceAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Owned cardless history for the history page, untracked. <paramref name="persistentSessionId"/> is the agent's
    /// pointer, which counts as ownership for an unstamped row.
    /// </summary>
    Task<AgentSession?> FindHistoryCursorAsync(
        Guid agentId, string? persistentSessionId, Guid cursor, CancellationToken ct);

    Task<List<AgentSession>> ListHistoryAsync(
        Guid agentId, string? persistentSessionId, DateTime? beforeCreatedAt, Guid? beforeId, int take, CancellationToken ct);

    /// <summary>
    /// Owned cardless history that is Claude or Grok, or any kind when <paramref name="supportsNativeResume"/> is set.
    /// The pointer is not ownership here.
    /// </summary>
    Task<bool> AnyResumableOwnedHistoryAsync(Guid agentId, bool supportsNativeResume, CancellationToken ct);

    /// <summary>Owned cardless Claude or Grok history. The pointer is not ownership here.</summary>
    Task<bool> AnyClaudeOrGrokOwnedHistoryAsync(Guid agentId, CancellationToken ct);

    /// <summary>A ref-only task that is still dispatched, working or blocked, untracked.</summary>
    Task<bool> HasRefOnlyWorkAsync(Guid agentId, CancellationToken ct);

    /// <summary>The newest task that names a worktree, untracked.</summary>
    Task<OwnedWorktreeHint?> LatestOwnedWorktreeAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent whose pointer is <paramref name="persistentSessionId"/>, tracked.</summary>
    Task<Agent?> FindAgentByPersistentSessionAsync(string persistentSessionId, CancellationToken ct);

    /// <summary>The supervision row, tracked.</summary>
    Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct);

    /// <summary>The card with its column, tracked.</summary>
    Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct);

    /// <summary>Queued cards with their columns, queue order then created-at, tracked.</summary>
    Task<List<Card>> ListQueuedCardsAsync(Guid agentId, CancellationToken ct);

    void AddSession(AgentSession session);

    void AddIncident(AgentIncident incident);

    void AddSupervisionState(AgentSupervisionState state);
}

/// <summary>A conversation whose process may still live on the remote runner that recorded it.</summary>
public sealed record EarlierSession(Guid Id, string RunnerId, DateTime StartedAt, SessionStatus Status, string? FailureReason);

/// <summary>The pointer and started-at read after the lost-commit agent row lock.</summary>
public readonly record struct LostCommitObservation(string? PersistentSessionId, DateTime? StartedAt);

/// <summary>One bound channel. A blank title is the external id.</summary>
public readonly record struct BoundChannelRow(string Provider, string Title);

/// <summary>The newest owned worktree hint. Null from the store means the agent has none.</summary>
public readonly record struct OwnedWorktreeHint(string? WorktreePath, string? WorktreeBranch, string? RepoPath);
