using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer supervision rows. Timestamp precision and contention are tested on PostgreSQL.</summary>
internal sealed class InMemoryHerdrSupervisionStateStore : IHerdrSupervisionStateStore
{
    public InMemoryRows<Agent> Agents { get; }
    public InMemoryRows<AgentSession> Sessions { get; }
    public InMemoryRows<AgentSupervisionState> States { get; }
    public InMemoryRows<AgentIncident> Incidents { get; }

    private AgentSupervisionState? _state;
    private readonly List<AgentIncident> _incidents = [];

    public InMemoryHerdrSupervisionStateStore(InMemoryUnitOfWork unitOfWork)
    {
        var db = unitOfWork.Database;
        Agents = db.Table(new InMemoryRows<Agent>(a => a.Id), a => a.Id);
        Sessions = db.Table(new InMemoryRows<AgentSession>(s => s.Id), s => s.Id);
        States = db.Table(new InMemoryRows<AgentSupervisionState>(s => s.AgentId), s => s.AgentId);
        Incidents = db.Table(new InMemoryRows<AgentIncident>(i => i.Id), i => i.Id);
        unitOfWork.Participate(Flush, Discard);
    }

    public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Agents.FirstOrDefault(a => a.Id == id));

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Sessions.FirstOrDefault(s => s.Id == id));

    public Task<AgentSupervisionState> LoadOrAddStateAsync(Guid agentId, CancellationToken ct)
    {
        _state = States.FirstOrDefault(s => s.AgentId == agentId)
            ?? new AgentSupervisionState { AgentId = agentId };
        return Task.FromResult(_state);
    }

    public void AddIncident(AgentIncident incident) => _incidents.Add(incident);

    private void Flush()
    {
        if (_state is { } state && !States.Update(state))
            States.Insert(state);
        foreach (var incident in _incidents)
            Incidents.Insert(incident);
        Discard();
    }

    private void Discard()
    {
        _state = null;
        _incidents.Clear();
    }
}
