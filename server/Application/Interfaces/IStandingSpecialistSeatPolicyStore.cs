using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>StandingSpecialistSeatPolicy.StartRefusalAsync</c>. Every read is
/// untracked.
/// </summary>
public interface IStandingSpecialistSeatPolicyStore
{
    Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct);

    /// <summary>The supervision states of the owner and the physical seat (one or two rows).</summary>
    Task<List<AgentSupervisionState>> ListSupervisionStatesAsync(Guid ownerId, Guid seatId, CancellationToken ct);

    Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct);

    /// <summary>The enabled candidate relation between the logical owner and this physical seat.</summary>
    Task<StandingSpecialistCandidateState?> FindEnabledCandidateAsync(Guid ownerId, Guid seatId, CancellationToken ct);
}
