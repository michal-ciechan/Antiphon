using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9: the tasks <c>DelegationCostBackfillService</c> re-prices.</summary>
public interface IDelegationCostBackfillStore
{
    /// <summary>
    /// Tasks with a session whose <see cref="AgentTask.CostPricingVersion"/> is below <paramref name="pricingVersion"/>,
    /// oldest first. The store's own instances: change them, then <see cref="SaveAsync"/>.
    /// </summary>
    Task<IReadOnlyList<AgentTask>> ListStaleAsync(int pricingVersion, CancellationToken ct);

    /// <summary>Commits the changes made to tasks this store returned.</summary>
    Task SaveAsync(IReadOnlyCollection<AgentTask> tasks, CancellationToken ct);
}
