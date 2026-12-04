using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ISpecialistTaskStore
{
    Task<Agent?> FindAgentBySlugAsync(string slug, CancellationToken ct);
    Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    Task<int> CountPendingAsync(Guid agentId, AgentTaskRole role, CancellationToken ct);
    Task<bool> ClosesSeatAsync(Guid agentId, CancellationToken ct);
    Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct);
    void AddRun(AgentTask task, AgentTaskEvent created);
    void DetachRun(AgentTask task, AgentTaskEvent created);
    Task<bool> HasIncidentSinceAsync(Guid agentId, AgentIncidentKind kind, DateTime since, CancellationToken ct);
    void AddIncident(AgentIncident incident);
}
