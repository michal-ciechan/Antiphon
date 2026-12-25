using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IHostBudgetStore"/> on an <see cref="InMemoryUnitOfWork"/>. Its
/// tables are registered with the unit of work's database (an owned transaction restores them on rollback); a tracked
/// row and staged adds are written by the unit of work's save, and a second budget for the same host is a duplicate key.
/// </summary>
internal sealed class InMemoryHostBudgetStore : IHostBudgetStore
{
    private readonly Dictionary<string, HostBudget> _tracked = new(StringComparer.Ordinal);
    private readonly List<HostBudget> _addedBudgets = [];
    private readonly List<AgentIncident> _addedAudits = [];

    public InMemoryHostBudgetStore(InMemoryUnitOfWork unitOfWork, InMemoryRows<HostBudget>? budgets = null,
        InMemoryRows<AgentIncident>? incidents = null)
    {
        Budgets = unitOfWork.Database.Table(budgets ?? new InMemoryRows<HostBudget>(b => b.HostId), b => b.HostId);
        Incidents = unitOfWork.Database.Table(incidents ?? new InMemoryRows<AgentIncident>(i => i.Id), i => i.Id);
        unitOfWork.Participate(Flush, Discard);
    }

    public InMemoryRows<HostBudget> Budgets { get; }
    public InMemoryRows<AgentIncident> Incidents { get; }

    public Task<IReadOnlyDictionary<string, HostBudget>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, HostBudget>>(Budgets.Snapshot().ToDictionary(b => b.HostId));

    public Task<HostBudget?> FindAsync(string hostId, CancellationToken ct) =>
        Task.FromResult(Budgets.FirstOrDefault(b => b.HostId == hostId));

    public Task<HostBudget?> FindTrackedAsync(string hostId, CancellationToken ct)
    {
        if (_tracked.TryGetValue(hostId, out var tracked))
            return Task.FromResult<HostBudget?>(tracked);
        var row = Budgets.FirstOrDefault(b => b.HostId == hostId);
        if (row is not null)
            _tracked[hostId] = row;
        return Task.FromResult(row);
    }

    public void Add(HostBudget budget) => _addedBudgets.Add(budget);

    public void AddAudit(AgentIncident incident) => _addedAudits.Add(incident);

    private void Flush()
    {
        foreach (var budget in _tracked.Values)
            Budgets.Update(budget);
        foreach (var budget in _addedBudgets)
        {
            if (!Budgets.TryInsert(budget, existing => existing.HostId == budget.HostId))
                throw new InMemoryWriteConflict(new SaveOutcome.DuplicateKey("PK_HostBudgets"));
            _tracked[budget.HostId] = budget;
        }
        _addedBudgets.Clear();
        foreach (var incident in _addedAudits)
            Incidents.Insert(incident);
        _addedAudits.Clear();
    }

    private void Discard()
    {
        _tracked.Clear();
        _addedBudgets.Clear();
        _addedAudits.Clear();
    }
}
