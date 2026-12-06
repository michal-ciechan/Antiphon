using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>HostCleanupAttentionService</c>. The bounds are constants,
/// so each query's limit stays a SQL literal; each read takes one row past its bound so the service can refuse an
/// incomplete inventory.
/// </summary>
public interface IHostCleanupAttentionStore
{
    const int HistoryBound = 10_000;
    const int OwnerBound = 100;
    const int HoldBound = 1000;

    /// <summary>
    /// The board's receipted runs finished at or before <paramref name="now"/>, by finish time then id, at most
    /// <see cref="HistoryBound"/> + 1.
    /// </summary>
    Task<List<HostCleanupRun>> ListHistoryAsync(Guid boardId, DateTime now, CancellationToken ct);

    /// <summary>The run's worktree candidates with the would-remove disposition.</summary>
    Task<int> CountEligibleWorktreesAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// The distinct (owner, refusal) pairs of the run's would-remove worktree candidates, by owner, at most
    /// <see cref="OwnerBound"/> + 1.
    /// </summary>
    Task<List<HostCleanupBacklogOwner>> ListBacklogOwnersAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// The board's undisposed holds that expired at or before <paramref name="now"/>, by expiry, at most
    /// <see cref="HoldBound"/> + 1.
    /// </summary>
    Task<List<HostCleanupHold>> ListExpiredHoldsAsync(Guid boardId, DateTime now, CancellationToken ct);
}

public sealed record HostCleanupBacklogOwner(string ExistingOwner, string? OwnerRefusalCode);
