using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>StandingContinuityState.HoldAsync</c>. The supervision row
/// is read tracked, and the staged rows are committed by the caller's <see cref="IUnitOfWork.SaveAsync"/>.
/// </summary>
public interface IStandingContinuityStore
{
    /// <summary>The agent's supervision row, tracked (a single-row read that throws on duplicates).</summary>
    Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct);

    void AddSupervisionState(AgentSupervisionState state);

    void AddIncident(AgentIncident incident);
}
