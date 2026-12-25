using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class VerificationCleanupStore(AppDbContext db) : IVerificationCleanupStore
{
    public async Task<AgentTask> ReloadTaskAsync(Guid taskId, CancellationToken ct)
    {
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId, ct);
        await db.Entry(task).ReloadAsync(ct);
        return task;
    }

    public Task<List<Guid>> ListExecutionIdsAsync(Guid taskId, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().Where(e => e.TaskId == taskId).Select(e => e.Id).ToListAsync(ct);

    public Task<VerificationExecution?> FindExecutionAsync(Guid taskId, Guid executionId, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().SingleOrDefaultAsync(e => e.Id == executionId && e.TaskId == taskId, ct);

    public async Task<VerificationExecution> ReloadExecutionAsync(Guid executionId, CancellationToken ct)
    {
        var execution = await db.VerificationExecutions.SingleAsync(e => e.Id == executionId, ct);
        await db.Entry(execution).ReloadAsync(ct);
        return execution;
    }
}
