using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HostLoadCapacityStore(AppDbContext db) : IHostLoadCapacityStore
{
    public async Task<IReadOnlyList<HostLoadCapacityTaskRow>> ListOpenTasksAsync(CancellationToken ct) =>
        await db.AgentTasks.AsNoTracking()
            .Where(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && !t.CapacityWaitRetained)
            .Select(t => new HostLoadCapacityTaskRow(t.RunnerId, t.ProjectId, t.Role))
            .ToListAsync(ct);
}
