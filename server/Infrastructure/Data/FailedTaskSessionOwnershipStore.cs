using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class FailedTaskSessionOwnershipStore(AppDbContext db) : IFailedTaskSessionOwnershipStore
{
    public Task<List<FailedTaskBindingRow>> ListTasksOnSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        LoadAsync(db.AgentTasks.AsNoTracking()
            .Where(task => task.AgentSessionId != null && sessionIds.Contains(task.AgentSessionId.Value)), ct);

    public Task<List<FailedTaskBindingRow>> ListTasksOnAgentsAsync(List<Guid> agentIds, CancellationToken ct) =>
        LoadAsync(db.AgentTasks.AsNoTracking()
            .Where(task => task.AgentId != null && agentIds.Contains(task.AgentId.Value)), ct);

    private static async Task<List<FailedTaskBindingRow>> LoadAsync(IQueryable<AgentTask> query, CancellationToken ct)
    {
        var rows = await query
            .Select(task => new
            {
                task.Id,
                task.AgentId,
                task.AgentSessionId,
                task.Status,
                task.CreatedAt,
                task.DispatchedAt,
            })
            .ToListAsync(ct);
        return rows.Select(task => new FailedTaskBindingRow(
            task.Id, task.AgentId, task.AgentSessionId, task.Status, task.CreatedAt, task.DispatchedAt)).ToList();
    }
}
