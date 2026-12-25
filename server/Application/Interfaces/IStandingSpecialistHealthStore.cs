using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IStandingSpecialistHealthStore
{
    Task<List<Guid>> ListOwnerIdsAsync(CancellationToken ct);
    Task<Agent?> ReadOwnerAsync(Guid ownerId, CancellationToken ct);
    Task<StandingSpecialistHealth?> LoadHealthAsync(Guid ownerId, CancellationToken ct);
    void AddHealth(StandingSpecialistHealth row);
    Task<StandingSpecialistRouting?> ReadRoutingAsync(Guid ownerId, CancellationToken ct);
    Task<bool> IsSuspendedAsync(Guid ownerId, CancellationToken ct);
    Task<List<SpecialistRequest>> LoadCompletedChecksAsync(Guid ownerId, CancellationToken ct);
    Task<SpecialistAttempt?> ReadAttemptAsync(Guid id, CancellationToken ct);
    Task<List<StandingSpecialistCandidateState>> ReadCandidatesAsync(Guid ownerId, CancellationToken ct);
    Task<List<AgentSession>> ReadSessionsAsync(Guid[] ids, CancellationToken ct);
    Task<List<ModelAvailabilityHold>> ReadCurrentHoldsAsync(DateTime now, CancellationToken ct);
    Task<HashSet<Guid>> ReadClosedSeatsAsync(CancellationToken ct);
    Task<DateTime?> ReadOldestWorkAsync(Guid[] physicalIds, CancellationToken ct);
    void AddIncident(AgentIncident row);
}
