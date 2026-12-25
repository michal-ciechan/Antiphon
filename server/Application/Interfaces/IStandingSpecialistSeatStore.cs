using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IStandingSpecialistSeatStore
{
    Task<List<Agent>> ReadOwnersAsync(string compatibilitySlug, CancellationToken ct);
    Task<List<Agent>> ReadAlternatesAsync(CancellationToken ct);
    Task<Agent?> FindOwnerAsync(Guid? id, CancellationToken ct);
    Task<Agent> ReadTrackedOwnerAsync(Guid id, CancellationToken ct);
    Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct);
    Task<List<StandingSpecialistCandidateState>> ReadTrackedCandidatesAsync(Guid ownerId, CancellationToken ct);
    Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct);
    Task<bool> HasEnabledCandidateAsync(Guid seatId, CancellationToken ct);
    Task<bool> HasOwnedWorkAsync(Guid seatId, CancellationToken ct);
    Task<bool> HasRunningSessionAsync(Guid sessionId, CancellationToken ct);
    void AddCandidate(StandingSpecialistCandidateState candidate);
    void AddAgent(Agent agent);
}
