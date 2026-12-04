using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SpecialistTaskStore(AppDbContext db) : ISpecialistTaskStore
{
    public Task<Agent?> FindAgentBySlugAsync(string slug, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Slug == slug, ct);

    public Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<int> CountPendingAsync(Guid agentId, AgentTaskRole role, CancellationToken ct) =>
        db.AgentTasks.CountAsync(t => t.AgentId == agentId && t.Role == role
            && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                || t.Status == AgentTaskStatus.Working), ct);

    public Task<bool> ClosesSeatAsync(Guid agentId, CancellationToken ct) =>
        CheckCompactionAdmission.ClosesSeatAsync(db, agentId, ct);

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public void AddRun(AgentTask task, AgentTaskEvent created)
    {
        db.AgentTasks.Add(task);
        db.AgentTaskEvents.Add(created);
    }

    public void DetachRun(AgentTask task, AgentTaskEvent created)
    {
        db.Entry(task).State = EntityState.Detached;
        db.Entry(created).State = EntityState.Detached;
    }

    public Task<bool> HasIncidentSinceAsync(Guid agentId, AgentIncidentKind kind, DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.AgentId == agentId && i.Kind == kind && i.CreatedAt >= since, ct);

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
