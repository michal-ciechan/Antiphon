using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkspaceUseAdmissionStore(AppDbContext db) : IWorkspaceUseAdmissionStore
{
    private static readonly AgentTaskStatus[] Live =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    public Task<List<LiveTaskWorkspace>> ListLiveTaskWorkspacesAsync(Guid excludedTaskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Id != excludedTaskId && Live.Contains(t.Status))
            .Select(t => new LiveTaskWorkspace(t.Id, t.WorktreePath, t.WorkingDirectory, t.WorktreeBranch))
            .ToListAsync(ct);

    public async Task<List<string>> ListLiveOwnerPathsAsync(CancellationToken ct)
    {
        var sessions = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping)
            .Select(s => s.Cwd)
            .ToListAsync(ct);
        var agents = await db.Agents.AsNoTracking()
            .Where(a => a.Status == AgentStatus.Running || a.PoolIdleSince != null)
            .Select(a => a.WorkingDirectory)
            .ToListAsync(ct);
        sessions.AddRange(agents);
        return sessions;
    }
}
