using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>CARD-1729 Phase 9: in-memory <see cref="IDelegationCostBackfillStore"/> over <see cref="Tasks"/>.</summary>
internal sealed class InMemoryDelegationCostBackfillStore : IDelegationCostBackfillStore
{
    public InMemoryRows<AgentTask> Tasks { get; } = new(task => task.Id);

    public Task<IReadOnlyList<AgentTask>> ListStaleAsync(int pricingVersion, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AgentTask>>(Tasks.Snapshot()
            .Where(t => t.CostPricingVersion < pricingVersion && t.AgentSessionId != null)
            .OrderBy(t => t.CreatedAt)
            .ToList());

    public Task SaveAsync(IReadOnlyCollection<AgentTask> tasks, CancellationToken ct)
    {
        foreach (var task in tasks)
            if (!Tasks.Update(task))
                throw new InvalidOperationException($"Task {task.Id} no longer exists.");
        return Task.CompletedTask;
    }
}
