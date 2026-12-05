using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WatchdogStore(AppDbContext db) : IWatchdogStore
{
    private static readonly SessionStatus[] ActiveStatuses = [SessionStatus.Starting, SessionStatus.Running];

    public async Task<List<WatchdogActiveSession>> ListActiveSessionsAsync(
        IReadOnlyList<Guid> liveSessionIds, CancellationToken ct)
    {
        var rows = await db.AgentSessions
            .AsNoTracking()
            .Where(s => liveSessionIds.Contains(s.Id) && ActiveStatuses.Contains(s.Status))
            .Select(s => new { s.Id, s.AgentKind, s.StartedAt })
            .ToListAsync(ct);
        return rows.Select(s => new WatchdogActiveSession(s.Id, s.AgentKind, s.StartedAt)).ToList();
    }

    public Task<List<Guid>> ListBoundWorkingTaskIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .Select(t => t.Id).Take(2).ToListAsync(ct);
}
