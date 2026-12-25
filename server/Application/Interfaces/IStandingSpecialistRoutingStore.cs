using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IStandingSpecialistRoutingStore
{
    // The locked read obtains the owner row and its values in one statement.
    Task<Agent?> ReadOwnerAsync(Guid agentId, bool locked, CancellationToken ct);
    Task<StandingSpecialistRouting?> ReadRoutingAsync(Guid agentId, CancellationToken ct);
    Task<StandingSpecialistHealth?> ReadHealthAsync(Guid agentId, CancellationToken ct);
    Task<List<StandingSpecialistCandidateState>> ReadCandidatesAsync(Guid agentId, CancellationToken ct);
    Task<List<StandingSpecialistCandidateState>> ReadEnabledCandidatesAsync(Guid agentId, CancellationToken ct);
    Task<List<StandingSpecialistCandidateState>> ReadOrderedCandidatesAsync(Guid agentId, CancellationToken ct);
    void Add(StandingSpecialistRouting row);
    void Add(StandingSpecialistCandidateState row);
    void Detach(StandingSpecialistRouting row);
    void Detach(StandingSpecialistCandidateState row);
}
