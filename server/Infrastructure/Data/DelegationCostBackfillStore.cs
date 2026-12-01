using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IDelegationCostBackfillStore"/> over the scoped <see cref="AppDbContext"/>. The
/// listed tasks are tracked and <see cref="SaveAsync"/> is the context's own save.
/// </summary>
public sealed class DelegationCostBackfillStore(AppDbContext db) : IDelegationCostBackfillStore
{
    public async Task<IReadOnlyList<AgentTask>> ListStaleAsync(int pricingVersion, CancellationToken ct) =>
        await db.AgentTasks
            .Where(t => t.CostPricingVersion < pricingVersion && t.AgentSessionId != null)
            .OrderBy(t => t.CreatedAt)
            .ToListAsync(ct);

    public Task SaveAsync(IReadOnlyCollection<AgentTask> tasks, CancellationToken ct) => db.SaveChangesAsync(ct);
}
