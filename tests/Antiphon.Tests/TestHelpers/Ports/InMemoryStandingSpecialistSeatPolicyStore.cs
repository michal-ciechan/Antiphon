using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>CARD-1729 Phase 9, round (d): in-memory <see cref="IStandingSpecialistSeatPolicyStore"/> over plain lists.</summary>
internal sealed class InMemoryStandingSpecialistSeatPolicyStore : IStandingSpecialistSeatPolicyStore
{
    public List<Agent> Agents { get; } = [];
    public List<AgentSupervisionState> SupervisionStates { get; } = [];
    public List<StandingSpecialistRouting> Routings { get; } = [];
    public List<StandingSpecialistCandidateState> Candidates { get; } = [];

    public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Agents.SingleOrDefault(a => a.Id == id));

    public Task<List<AgentSupervisionState>> ListSupervisionStatesAsync(Guid ownerId, Guid seatId, CancellationToken ct) =>
        Task.FromResult(SupervisionStates.Where(s => s.AgentId == ownerId || s.AgentId == seatId).ToList());

    public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct) =>
        Task.FromResult(Routings.SingleOrDefault(r => r.AgentId == ownerId));

    public Task<StandingSpecialistCandidateState?> FindEnabledCandidateAsync(Guid ownerId, Guid seatId, CancellationToken ct) =>
        Task.FromResult(Candidates.SingleOrDefault(c => c.AgentId == ownerId && c.PhysicalAgentId == seatId && c.Enabled));
}
