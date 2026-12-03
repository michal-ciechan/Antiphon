using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Supervision observations over the same unit of work as the agent row lock.</summary>
public interface IHerdrSupervisionStateStore
{
    Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct);
    Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct);
    Task<AgentSupervisionState> LoadOrAddStateAsync(Guid agentId, CancellationToken ct);
    void AddIncident(AgentIncident incident);
}
