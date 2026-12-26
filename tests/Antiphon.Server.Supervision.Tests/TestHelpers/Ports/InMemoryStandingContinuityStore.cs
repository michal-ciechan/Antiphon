using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IStandingContinuityStore"/>. A found supervision row is the stored
/// instance (tracked: edits are visible at once); added rows are staged until the unit of work saves.
/// </summary>
internal sealed class InMemoryStandingContinuityStore : IStandingContinuityStore
{
    private readonly List<AgentSupervisionState> _stagedStates = [];
    private readonly List<AgentIncident> _stagedIncidents = [];

    public InMemoryStandingContinuityStore(InMemoryUnitOfWork work) =>
        work.Participate(
            () =>
            {
                States.AddRange(_stagedStates);
                Incidents.AddRange(_stagedIncidents);
                _stagedStates.Clear();
                _stagedIncidents.Clear();
                Saves++;
            },
            () =>
            {
                _stagedStates.Clear();
                _stagedIncidents.Clear();
            });

    public List<AgentSupervisionState> States { get; } = [];
    public List<AgentIncident> Incidents { get; } = [];
    public int Saves { get; private set; }

    public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(States.SingleOrDefault(s => s.AgentId == agentId));

    public void AddSupervisionState(AgentSupervisionState state) => _stagedStates.Add(state);

    public void AddIncident(AgentIncident incident) => _stagedIncidents.Add(incident);
}
