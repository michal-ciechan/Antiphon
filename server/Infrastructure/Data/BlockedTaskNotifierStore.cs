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

    public Task<List<AgentTaskEvent>> ListEventsAsync(IReadOnlyCollection<Guid> requestedTaskIds, CancellationToken ct)
    {
        // A List local named taskIds, as the notifiers captured it, so the query and its parameter (@__taskIds_0) stay the same.
        var taskIds = requestedTaskIds as List<Guid> ?? requestedTaskIds.ToList();
        return db.AgentTaskEvents.AsNoTracking().Where(e => taskIds.Contains(e.AgentTaskId)).ToListAsync(ct);
    }

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
