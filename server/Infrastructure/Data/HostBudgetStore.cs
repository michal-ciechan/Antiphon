using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IHostBudgetStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class HostBudgetStore(AppDbContext db) : IHostBudgetStore
{
    public async Task<IReadOnlyDictionary<string, HostBudget>> ListAsync(CancellationToken ct) =>
        await db.HostBudgets.AsNoTracking().ToDictionaryAsync(b => b.HostId, ct);

    public Task<HostBudget?> FindAsync(string hostId, CancellationToken ct) =>
        db.HostBudgets.AsNoTracking().FirstOrDefaultAsync(b => b.HostId == hostId, ct);

    public Task<HostBudget?> FindTrackedAsync(string hostId, CancellationToken ct) =>
        db.HostBudgets.FirstOrDefaultAsync(b => b.HostId == hostId, ct);

    public void Add(HostBudget budget) => db.HostBudgets.Add(budget);

    public void AddAudit(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
