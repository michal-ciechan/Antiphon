using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BlockedTaskSyncRecoveryStore(AppDbContext db) : IBlockedTaskSyncRecoveryStore
{
    public bool HasPendingChanges => db.ChangeTracker.HasChanges();

    public Task<List<Guid>> ListDueIdsAsync(DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking()
            .Where(p => p.SyncState == AgentTaskParkSyncState.Pending && p.SyncNextAttemptAt <= now)
            .OrderBy(p => p.SyncNextAttemptAt).ThenBy(p => p.Id).Select(p => p.Id).Take(32).ToListAsync(ct);

    public Task<AgentTaskPark?> FindParkAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<AgentTaskPark> ReadParkAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskParks.AsNoTracking().SingleAsync(p => p.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<int> PaceAsync(Guid id, long revision, int paced, DateTime next, string refusal, DateTime due, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == id && p.Revision == revision)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.SyncState, AgentTaskParkSyncState.Pending)
                .SetProperty(p => p.SyncAttempts, paced)
                .SetProperty(p => p.SyncNextAttemptAt, next)
                .SetProperty(p => p.SyncReasonCode, refusal)
                .SetProperty(p => p.UpdatedAt, due).SetProperty(p => p.Revision, p => p.Revision + 1), ct);

    public Task<int> HoldAsync(Guid id, long revision, string refusal, DateTime due, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == id && p.Revision == revision)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.SyncState, AgentTaskParkSyncState.Held)
                .SetProperty(p => p.SyncReasonCode, refusal)
                .SetProperty(p => p.SyncNextAttemptAt, (DateTime?)null)
                .SetProperty(p => p.UpdatedAt, due).SetProperty(p => p.Revision, p => p.Revision + 1), ct);

    public Task<int> ClaimAsync(Guid id, long revision, int attempts, DateTime next, DateTime due, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == id && p.Revision == revision)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.SyncAttempts, attempts)
                .SetProperty(p => p.SyncNextAttemptAt, next).SetProperty(p => p.SyncReasonCode, "park_sync_pending")
                .SetProperty(p => p.UpdatedAt, due).SetProperty(p => p.Revision, p => p.Revision + 1), ct);

    public Task<int> RecordResultAsync(AgentTaskPark park, AgentTaskParkSyncState state, string reason, bool ready, DateTime now, CancellationToken ct) =>
        db.AgentTaskParks.Where(p => p.Id == park.Id && p.Revision == park.Revision
                && p.SyncState == AgentTaskParkSyncState.Pending && p.SyncSourceSha == park.SyncSourceSha)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.SyncState, state)
                .SetProperty(p => p.SyncReasonCode, reason)
                .SetProperty(p => p.SyncNextAttemptAt, state == AgentTaskParkSyncState.Pending ? park.SyncNextAttemptAt : null)
                .SetProperty(p => p.SourceReadyAt, ready ? now : (DateTime?)null)
                .SetProperty(p => p.UpdatedAt, now).SetProperty(p => p.Revision, p => p.Revision + 1), ct);
}
