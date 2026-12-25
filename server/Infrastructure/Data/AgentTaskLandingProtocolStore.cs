using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskLandingProtocolStore(AppDbContext db) : IAgentTaskLandingProtocolStore
{
    public Task<AgentTaskLanding> RequireOperationAsync(Guid id, Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.SingleAsync(o => o.Id == id && o.TaskId == taskId, ct);

    public Task<AgentTaskLanding?> FindOperationAsync(Guid id, Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandings.SingleOrDefaultAsync(o => o.Id == id && o.TaskId == taskId, ct);

    public Task ReloadAsync(AgentTaskLanding operation, CancellationToken ct) => db.Entry(operation).ReloadAsync(ct);

    public Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct) => db.Entry(request).ReloadAsync(ct);

    public Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<string?> FindTaskFilterAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == id).Select(t => t.LandVerifyFilter).SingleOrDefaultAsync(ct);

    public Task<CardWorktreeCleanupEndpoint?> FindCleanupEndpointAsync(Guid requestId, Guid taskId, Guid operationId, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.AsNoTracking().SingleOrDefaultAsync(e => e.OperationId == requestId
            && e.Target.TaskId == taskId && e.Target.LandingOperationId == operationId, ct);

    public Task<AgentTaskLandRequest?> FindRequestAsync(Guid id, Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id && r.TaskId == taskId, ct);

    public Task<AgentTaskLandRequest?> FindPendingRequestAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandRequests.SingleOrDefaultAsync(r => r.TaskId == taskId && r.IsPending, ct);

    public Task<LandingVerificationHistory?> FindLatestVerificationAsync(Guid excludingId, string target, DateTime cutoff, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking()
            .Where(row => row.Id != excludingId && row.TargetBeforeSha == target && row.UpdatedAt >= cutoff
                && (row.VerificationFailureStep == "build" || row.VerificationPassed || row.VerificationFailureStep == "tests"))
            .OrderByDescending(row => row.UpdatedAt).ThenByDescending(row => row.Id)
            .Select(row => new LandingVerificationHistory(row.Id, row.TaskId, row.UpdatedAt, row.VerificationFailureStep,
                row.VerificationFailureOutput, row.VerificationFailingProjects))
            .FirstOrDefaultAsync(ct);

    public void Add(AgentTaskLanding operation) => db.AgentTaskLandings.Add(operation);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
