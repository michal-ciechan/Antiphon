using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskLandSourceStore(AppDbContext db) : IAgentTaskLandSourceStore
{
    public ITaskWorkspaceContextStore WorkspaceContexts { get; } = new TaskWorkspaceContextStore(db);

    public ILandApprovalStore Approvals { get; } = new LandApprovalStore(db);

    public ILandRecoveryWitnessStore Witnesses { get; } = new LandRecoveryWitnessStore(db);

    public Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct) => db.Entry(request).ReloadAsync(ct);

    public Task<AgentTaskLanding?> FindResolvedLandingAsync(Guid id, AgentTask task, CancellationToken ct) =>
        db.AgentTaskLandings.SingleOrDefaultAsync(o => o.Id == id && o.TaskId == task.Id, ct);

    public Task<AgentTaskLanding?> FindPredecessorLandingAsync(Guid activeId, AgentTask task, CancellationToken ct) =>
        db.AgentTaskLandings.SingleOrDefaultAsync(o => o.Id == activeId && o.TaskId == task.Id, ct);

    public Task<AgentTaskLanding> GetPreviousLandingAsync(Guid existingId, CancellationToken ct) =>
        db.AgentTaskLandings.SingleAsync(o => o.Id == existingId, ct);

    public Task<AgentTask?> FindRecoverySourceAsync(Guid sourceId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == sourceId, ct);

    public Task<bool> SourceHasPendingRequestAsync(AgentTask source, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking()
            .AnyAsync(r => r.TaskId == source.Id && r.IsPending, ct);

    public Task<AgentTaskLandRequest?> FindSupersededRequestAsync(Guid oldId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == oldId, ct);

    public Task<AgentTaskLandRequest?> FindCommittedRequestAsync(AgentTaskLandRequest request, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == request.Id, ct);

    public Task<AgentTask?> FindRequestOwnerAsync(AgentTaskLandRequest request, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == request.TaskId, ct);
}
