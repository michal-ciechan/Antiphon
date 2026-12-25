using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AbandonedLandingStore(AppDbContext db) : IAbandonedLandingStore
{
    public async Task<IReadOnlyList<Guid>> ListCandidatesAsync(DateTime cutoff, LandPhase[] phases, CancellationToken ct) =>
        await db.AgentTaskLandings.AsNoTracking()
            .Where(o => o.Active
                && o.Publication == LandPublicationOutcome.Unconfirmed
                && o.RemoteConfirmedAt == null
                && phases.Contains(o.Phase)
                && o.UpdatedAt < cutoff)
            .OrderBy(o => o.UpdatedAt).ThenBy(o => o.Id)
            .Select(o => o.Id)
            .ToListAsync(ct);

    public Task<Guid?> FindTaskIdAsync(Guid operationId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().Where(o => o.Id == operationId)
            .Select(o => (Guid?)o.TaskId).SingleOrDefaultAsync(ct);

    public Task<AgentTaskLanding?> LoadTrackedAsync(Guid operationId, CancellationToken ct) =>
        db.AgentTaskLandings.SingleOrDefaultAsync(o => o.Id == operationId, ct);

    public Task<AbandonedLandingTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new AbandonedLandingTask(t.Status, t.CurrentLandRequestId)).SingleOrDefaultAsync(ct);

    public Task<bool> HasPendingRequestAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AnyAsync(r => r.TaskId == taskId && r.IsPending, ct);

    public Task<LandRequestState?> ReadRequestStateAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().Where(r => r.Id == requestId)
            .Select(r => (LandRequestState?)r.State).SingleOrDefaultAsync(ct);

    public void AddWarning(AgentTaskEvent warning) => db.AgentTaskEvents.Add(warning);
}
