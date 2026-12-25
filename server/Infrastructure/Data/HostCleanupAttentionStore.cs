using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HostCleanupAttentionStore(AppDbContext db) : IHostCleanupAttentionStore
{
    public Task<List<HostCleanupRun>> ListHistoryAsync(Guid boardId, DateTime now, CancellationToken ct) =>
        db.HostCleanupRuns.AsNoTracking().Where(run => run.BoardId == boardId &&
            run.ReceiptDigest != null && run.FinishedAt <= now)
            .OrderBy(run => run.FinishedAt).ThenBy(run => run.Id).Take(IHostCleanupAttentionStore.HistoryBound + 1)
            .ToListAsync(ct);

    public Task<int> CountEligibleWorktreesAsync(Guid runId, CancellationToken ct) =>
        db.HostCleanupCandidates.AsNoTracking()
            .CountAsync(candidate => candidate.RunId == runId && candidate.Worktree &&
                candidate.Disposition == "would-remove", ct);

    public async Task<List<HostCleanupBacklogOwner>> ListBacklogOwnersAsync(Guid runId, CancellationToken ct) =>
        (await db.HostCleanupCandidates.AsNoTracking().Where(candidate =>
                candidate.RunId == runId && candidate.Worktree && candidate.Disposition == "would-remove")
            .Select(candidate => new { candidate.ExistingOwner, candidate.OwnerRefusalCode })
            .Distinct().OrderBy(candidate => candidate.ExistingOwner).Take(IHostCleanupAttentionStore.OwnerBound + 1)
            .ToListAsync(ct))
        .Select(row => new HostCleanupBacklogOwner(row.ExistingOwner, row.OwnerRefusalCode)).ToList();

    public Task<List<HostCleanupHold>> ListExpiredHoldsAsync(Guid boardId, DateTime now, CancellationToken ct) =>
        db.HostCleanupHolds.AsNoTracking().Where(hold => hold.BoardId == boardId &&
            hold.DisposedAt == null && hold.ExpiresAt <= now).OrderBy(hold => hold.ExpiresAt)
            .Take(IHostCleanupAttentionStore.HoldBound + 1)
            .ToListAsync(ct);
}
