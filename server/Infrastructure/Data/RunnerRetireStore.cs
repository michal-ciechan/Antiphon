using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RunnerRetireStore(AppDbContext db) : IRunnerRetireStore
{
    public Task<List<SessionRunnerState>> ListRetiringAsync(CancellationToken ct) =>
        db.SessionRunnerStates
            .Where(row => row.Draining && row.RetireWhenIdle && row.RetiredAt == null)
            .ToListAsync(ct);

    public Task<bool> HasBoundSessionAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.RunnerId == runnerId
            && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed, ct);

    public Task<List<Guid>> ListQueuedUnboundTaskIdsAsync(string runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.RunnerId == runnerId && t.Status == AgentTaskStatus.Queued
                && t.AgentSessionId == null)
            .Select(t => t.Id).ToListAsync(ct);

    public Task<SessionRunnerState?> FindStateAsync(string runnerId, CancellationToken ct) =>
        db.SessionRunnerStates.SingleOrDefaultAsync(s => s.RunnerId == runnerId, ct);

    public Task<List<AgentSession>> ListBoundSessionsAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions
            .Where(s => s.RunnerId == runnerId
                && s.Status != SessionStatus.Stopped && s.Status != SessionStatus.Failed)
            .ToListAsync(ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
