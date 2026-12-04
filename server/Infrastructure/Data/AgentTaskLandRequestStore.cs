using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class AgentTaskLandRequestStore(AppDbContext db) : IAgentTaskLandRequestStore
{
    public Task ReloadAsync(AgentTask task, CancellationToken ct) => db.Entry(task).ReloadAsync(ct);
    public Task ReloadAsync(AgentTaskLandRequest request, CancellationToken ct) => db.Entry(request).ReloadAsync(ct);
    public Task ReloadAsync(AgentTaskLanding operation, CancellationToken ct) => db.Entry(operation).ReloadAsync(ct);
    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
    public void AddOperation(AgentTaskLanding operation) => db.AgentTaskLandings.Add(operation);
}
