using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentTaskLandRequestStore
{
    Task ReloadAsync(AgentTask task, CancellationToken ct);
    Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct);
    Task ReloadAsync(AgentTaskLanding operation, CancellationToken ct);
    void AddEvent(AgentTaskEvent taskEvent);
    void AddOperation(AgentTaskLanding operation);
}
