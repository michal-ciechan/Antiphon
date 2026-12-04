using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HostCleanupStore(AppDbContext db) : IHostCleanupStore
{
    public Task<HostCleanupRun?> FindAsync(Guid id, CancellationToken ct) =>
        db.HostCleanupRuns.AsNoTracking().SingleOrDefaultAsync(run => run.Id == id, ct);

    public Task<HostCleanupRun?> FindForBoardAsync(Guid boardId, Guid id, CancellationToken ct) =>
        db.HostCleanupRuns.AsNoTracking().SingleOrDefaultAsync(run => run.BoardId == boardId && run.Id == id, ct);

    public Task<HostCleanupRun?> FindPendingAsync(Guid id, CancellationToken ct) =>
        db.HostCleanupRuns.AsNoTracking().SingleOrDefaultAsync(run => run.Id == id && run.InvalidationPending, ct);

    public async Task<IReadOnlyList<Guid>> ListPendingIdsAsync(CancellationToken ct) =>
        await db.HostCleanupRuns.AsNoTracking().Where(run => run.InvalidationPending)
            .OrderBy(run => run.PlannedAt).ThenBy(run => run.Id).Select(run => run.Id)
            .Take(200).ToListAsync(ct);

    public async Task<(int Count, IReadOnlyList<HostCleanupCandidate> Rows)> ReadCandidatesAsync(
        Guid runId, int offset, int take, CancellationToken ct)
    {
        var query = db.HostCleanupCandidates.AsNoTracking().Where(candidate => candidate.RunId == runId);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(candidate => candidate.Ordinal).Skip(offset).Take(take).ToListAsync(ct);
        return (count, rows);
    }

    public void Add(HostCleanupRun run) => db.HostCleanupRuns.Add(run);
}
