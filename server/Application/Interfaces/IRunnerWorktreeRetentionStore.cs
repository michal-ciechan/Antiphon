using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>RunnerWorktreeRetentionService</c> (scoped, on the tick's or
/// the request's scope). Runs, candidate rows, cursors and the cleared task are tracked here and committed by the same
/// scope's <see cref="IUnitOfWork"/>; every other read is untracked. The tick lock is a session advisory lock on this
/// store's connection (CARD-1804), which the transaction-scoped <see cref="IAdvisoryLocks"/> does not express, so its SQL
/// stays here unchanged.
/// </summary>
public interface IRunnerWorktreeRetentionStore
{
    /// <summary>Opens the connection and tries the tick lock without waiting; the connection stays open only when granted.</summary>
    Task<bool> TryLockTickAsync();

    /// <summary>Releases the tick lock on the open connection; a failure throws.</summary>
    Task UnlockTickAsync();

    /// <summary>
    /// After a failed unlock: terminates this connection's backend (its own admin-shutdown answer is the break working)
    /// and clears the connection pool. Returns the break and pool-clear failures, null when each worked.
    /// </summary>
    Task<(string? BreakFailure, string? ClearFailure)> BreakTickConnectionAsync();

    /// <summary>Closes the connection the tick lock held open; a failure throws.</summary>
    Task CloseTickConnectionAsync();

    /// <summary>Whether this connection's backend still holds the tick lock; a dropped connection throws.</summary>
    Task<bool> TickLockHeldAsync();

    /// <summary>This connection's backend pid and start time while it holds the tick lock; null otherwise. Failures throw.</summary>
    Task<(int ProcessId, DateTime BackendStartedAt)?> ReadTickLockOwnerAsync(CancellationToken ct);

    /// <summary>Whether that backend generation still holds the tick lock, read on this store's own connection (opened and closed here).</summary>
    Task<bool> TickLockHeldByAsync(int processId, DateTime backendStartedAt, CancellationToken ct);

    void AddRun(WorktreeResidueRun run);

    /// <summary>The run, tracked.</summary>
    Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct);

    void AddCandidate(WorktreeResidueRunCandidate candidate);

    void AddCursor(WorktreeResidueCandidateCursor cursor);

    /// <summary>The cursors with these keys, tracked.</summary>
    Task<List<WorktreeResidueCandidateCursor>> ListCursorsAsync(List<string> keys, CancellationToken ct);

    /// <summary>The earliest-evaluated candidate row of the run for that batch, lane, runner and path, tracked.</summary>
    Task<WorktreeResidueRunCandidate?> FindReceiptAsync(Guid runId, Guid batchId, string lane, string runnerId, string path,
        CancellationToken ct);

    /// <summary>The task, tracked (it must exist).</summary>
    Task<AgentTask> GetTaskForUpdateAsync(Guid taskId, CancellationToken ct);

    void AddTaskEvent(AgentTaskEvent taskEvent);

    /// <summary>The runner's tasks with a remote mirror path, oldest completion first then id, untracked.</summary>
    Task<List<AgentTask>> ListMirrorPopulationAsync(string runnerId, CancellationToken ct);

    /// <summary>The task, untracked.</summary>
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    Task<bool> HasPendingLandRequestAsync(Guid taskId, CancellationToken ct);

    Task<bool> HasUnpaidSyncDebtAsync(Guid taskId, CancellationToken ct);

    /// <summary>Whether another open (Queued, Dispatched, Working, Blocked) task uses the path as its remote or local worktree.</summary>
    Task<bool> IsPathSharedAsync(Guid taskId, string path, CancellationToken ct);

    /// <summary>The session ids on the task's events.</summary>
    Task<List<Guid>> ListEventSessionIdsAsync(Guid taskId, CancellationToken ct);

    /// <summary>Whether any of the sessions is Created, Starting, Running or Stopping.</summary>
    Task<bool> AnyLiveSessionAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>The runner's evidence owners finished by <paramref name="cutoff"/>, by id, at most 100 001 (one past the census limit).</summary>
    Task<List<(Guid Id, Guid ConcurrencyToken)>> ListEvidenceOwnersAsync(string runnerId, DateTime cutoff, CancellationToken ct);

    /// <summary>A bounded census of eligible Debug owners, including the cross-runner hold and prefix checks.</summary>
    Task<List<(Guid Id, Guid ConcurrencyToken)>> ListDebugEvidenceOwnersAsync(string runnerId, DateTime cutoff, CancellationToken ct);

    Task<Guid?> FindDebugEvidenceOwnerTokenAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct);

    /// <summary>Atomically records a Debug disposition and updates its run counters once.</summary>
    Task<bool> InsertDebugReceiptAsync(WorktreeResidueRunCandidate receipt, CancellationToken ct);

    Task EnsureDebugRunAsync(WorktreeResidueRun run, CancellationToken ct);

    Task<WorktreeResidueRunCandidate?> FindDebugReceiptAsync(Guid id, CancellationToken ct);

    Task RefreshRunAsync(WorktreeResidueRun run, CancellationToken ct);

    /// <summary>The evidence owner's concurrency token, or null when the task is not an eligible owner.</summary>
    Task<Guid?> FindEvidenceOwnerTokenAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct);

    Task<bool> IsEvidenceOwnerAsync(string runnerId, DateTime cutoff, Guid taskId, CancellationToken ct);

    /// <summary>Up to two tasks whose id text starts with the eight-hex <paramref name="prefix"/> (two means ambiguous).</summary>
    Task<List<(Guid Id, AgentTaskStatus Status)>> ListTasksByIdPrefixAsync(string prefix, CancellationToken ct);
}

/// <summary>CARD-1804 (A-1): one tick lock key per database, shared by every server process on it.</summary>
public static class RunnerWorktreeRetentionTickLock
{
    public const string Key = "antiphon.runner-worktree-retention.tick";
}
