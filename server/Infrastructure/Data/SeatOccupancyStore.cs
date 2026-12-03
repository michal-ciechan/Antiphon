using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SeatOccupancyStore(AppDbContext db) : ISeatOccupancyStore
{
    public Task<int> CountLocalActiveAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(AgentTaskRoles.NotSpecialist)
            .CountAsync(t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                && !t.CapacityWaitRetained
                && (t.RunnerId == null || t.RunnerId == ""), ct);

    public Task<List<SeatDesktopSession>> ListLiveSessionsAsync(string hostId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.RunnerId == hostId
                && (s.Status == SessionStatus.Created || s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping))
            .Select(s => new SeatDesktopSession(s.Id, s.StartedAt))
            .ToListAsync(ct);

    public Task<int> CountPendingLaunchesAsync(string hostId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().CountAsync(t => t.RunnerId == hostId
            && t.Status == AgentTaskStatus.Queued && t.AgentSessionId == null
            && t.RemoteWorktreePath != null, ct);

    public Task<int> CountDispatchedWorkingAsync(string hostId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().CountAsync(t => t.RunnerId == hostId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct) =>
        SeatDesktopJoin.LoadAsync(db, sessionIds, ct);

    public void AddSample(HostOccupancySample sample) => db.HostOccupancySamples.Add(sample);
}
