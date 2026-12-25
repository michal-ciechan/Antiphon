using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HostStatsCountersStore(AppDbContext db) : IHostStatsCountersStore
{
    public Task<List<HostStatsTaskRow>> ListOpenTaskRowsAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked)
            .Select(t => new HostStatsTaskRow(t.Role, t.AgentKind, t.RunnerId, t.Status,
                t.CapacityWaitRetained, t.LandRequestedAt != null, t.AgentSessionId,
                t.Workspace == WorkspaceMode.Worktree && t.Status == AgentTaskStatus.Dispatched && t.AgentSessionId == null))
            .ToListAsync(ct);
}
