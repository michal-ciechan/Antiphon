using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BlockedTaskNotifierStore(AppDbContext db) : IBlockedTaskNotifierStore
{
    public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().Where(c => c.DigestEnabled).Select(c => c.Id).ToListAsync(ct);

    public Task<List<AgentTask>> ListBlockedTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Blocked)
            .Where(AgentTaskRoles.NotSpecialist)
            .ToListAsync(ct);

    public Task<List<AgentTaskEvent>> ListEventsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
    {
        // A List parameter, as the notifier passed it, so the query and its parameter stay the same.
        var ids = taskIds as List<Guid> ?? taskIds.ToList();
        return db.AgentTaskEvents.AsNoTracking().Where(e => ids.Contains(e.AgentTaskId)).ToListAsync(ct);
    }

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
