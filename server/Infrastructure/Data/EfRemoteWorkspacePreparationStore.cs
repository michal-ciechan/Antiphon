using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public class EfRemoteWorkspacePreparationStore(AppDbContext db)
{
    protected AppDbContext Context { get; } = db;

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        Context.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public void AddEvent(AgentTaskEvent entry) =>
        Context.AgentTaskEvents.Add(entry);

    public Task IncrementFailureAsync(Guid taskId, DateTime notBefore, CancellationToken ct) =>
        Context.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.RemotePrepFailures, t => t.RemotePrepFailures + 1)
            .SetProperty(t => t.DispatchNotBeforeAt, notBefore), ct);
}
