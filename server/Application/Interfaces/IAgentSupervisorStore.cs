using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentSupervisorService</c> reads and writes on the caller's context.
/// Tracked reads are the ones the service mutates and saves through the scope's unit of work. The prune and the
/// savepoint use the same SQL and the same current transaction the service used when it held the context.
/// </summary>
public interface IAgentSupervisorStore
{
    Task<List<StandingRecoveryCandidate>> ListStandingRecoveryCandidatesAsync(CancellationToken ct);
    Task<List<StandingAgentWait>> ListStandingWaitsAsync(CancellationToken ct);
    Task<List<StandingWaitRecipient>> ListUnnotifiedCallersAsync(Guid[] taskIds, CancellationToken ct);
    void AddNotice(TaskSupervisionNotice notice);
    Task<HashSet<string>> ExistingAlertKeysAsync(string[] keys, CancellationToken ct);
    Task<List<PendingNotesAgedRow>> ListAgedPendingNotesAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>Always-on agents, oldest first, tracked.</summary>
    Task<List<Agent>> ListAlwaysOnAsync(CancellationToken ct);

    /// <summary>The untracked Herdr hold time, or null when the agent has no supervision row.</summary>
    Task<DateTime?> ReadHerdrFailureHeldAtAsync(Guid agentId, CancellationToken ct);

    /// <summary>Reloads the tracked agent from the database.</summary>
    Task ReloadAgentAsync(Agent agent, CancellationToken ct);

    /// <summary>Whether a crash incident for the session was recorded at or after <paramref name="since"/>.</summary>
    Task<bool> HasCrashSinceAsync(Guid agentId, Guid sessionId, DateTime? since, CancellationToken ct);

    /// <summary>The persistent session, tracked. <paramref name="statuses"/> null means any status.</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, SessionStatus[]? statuses, CancellationToken ct);

    /// <summary>The session row untracked.</summary>
    Task<AgentSession?> FindSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary>An unfinished capacity wait for the agent or its <c>agent:{id:N}</c> consumer, tracked.</summary>
    Task<bool> HasOpenCapacityWaitAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent's unfinished wait, else the consumer-key wait. Two queries, tracked.</summary>
    Task<CapacityRecoveryWait?> FindOpenCapacityWaitAsync(Guid agentId, CancellationToken ct);

    /// <summary>The provider row for the kind, tracked.</summary>
    Task<CapacityRecoveryProviderState?> FindProviderAsync(AgentKind kind, CancellationToken ct);

    /// <summary>The agent row, tracked. Throws when it is missing.</summary>
    Task<Agent> RequireAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>The supervision row, tracked. Throws when it is missing.</summary>
    Task<AgentSupervisionState> RequireStateAsync(Guid agentId, CancellationToken ct);

    /// <summary>
    /// The tracked supervision row, reloaded unless it was added in this context, or a new unsaved row when none exists.
    /// </summary>
    Task<AgentSupervisionState> GetOrCreateStateAsync(Guid agentId, DateTime updatedAt, CancellationToken ct);

    /// <summary>An untracked start-failure incident whose reason is the hold key.</summary>
    Task<bool> HasStartFailureAsync(Guid agentId, string holdKey, CancellationToken ct);

    /// <summary>True while the agent's compaction episode is unresolved. The admission query is unchanged.</summary>
    Task<bool> BlocksAutomaticRestartAsync(Guid agentId, CancellationToken ct);

    /// <summary>Pending queue rows with no rules-refresh key, oldest first, untracked.</summary>
    Task<List<Guid>> ListPendingQueueIdsAsync(Guid sessionId, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    /// <summary>Forgets incidents added in this context and not yet saved.</summary>
    void DetachAddedIncidents();

    /// <summary>Reloads the supervision row unless the context is no longer tracking it.</summary>
    Task ReloadStateIfTrackedAsync(AgentSupervisionState state, CancellationToken ct);

    /// <summary>The newest standing-fresh-started incident, untracked.</summary>
    Task<AgentIncident?> LatestFreshStartedAsync(Guid agentId, CancellationToken ct);

    /// <summary>Whether an alert with this dedup key already exists for the agent.</summary>
    Task<bool> HasAlertAsync(Guid agentId, string dedupKey, CancellationToken ct);

    /// <summary>Whether the current transaction can create a savepoint. False when no transaction is open.</summary>
    bool CurrentTransactionSupportsSavepoints { get; }

    Task CreateSavepointAsync(string name, CancellationToken ct);

    Task RollbackToSavepointAsync(string name, CancellationToken ct);

    /// <summary>
    /// Deletes prunable incidents past <paramref name="cutoff"/> and past <paramref name="capPerAgent"/>, and returns
    /// the number of rows removed. Pending runner-slot intents and the current resume-note refusals stay. Standing
    /// boot receipts stay when <paramref name="retainAllStanding"/> is set, otherwise only <paramref name="protectedKeys"/>.
    /// </summary>
    Task<int> PruneIncidentsAsync(
        bool retainAllStanding,
        IReadOnlyList<string> protectedKeys,
        DateTime cutoff,
        int capPerAgent,
        CancellationToken ct);
}
