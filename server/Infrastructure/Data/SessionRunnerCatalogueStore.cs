using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SessionRunnerCatalogueStore(AppDbContext db) : ISessionRunnerCatalogueStore
{
    public Task<int> CountDesktopOccupiedAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(AgentTaskRoles.NotSpecialist)
            .CountAsync(
                t => (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
                    && !t.CapacityWaitRetained
                    && (t.RunnerId == null || t.RunnerId == ""),
                ct);

    public Task<int> CountRunnerSessionsAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().CountAsync(
            s => s.RunnerId == runnerId
                && (s.Status == SessionStatus.Created
                    || s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping),
            ct);

    public Task<int> CountRunnerPendingAsync(string runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().CountAsync(
            t => t.RunnerId == runnerId
                && t.Status == AgentTaskStatus.Queued
                && t.AgentSessionId == null
                && t.RemoteWorktreePath != null,
            ct);
}
