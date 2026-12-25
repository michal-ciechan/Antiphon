using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): <c>AgentReviewCheckpointService</c>'s reads and its add. The add is tracked; the service saves
/// it through the unit of work.
/// </summary>
public interface IAgentReviewCheckpointStore
{
    /// <summary>The agent with <paramref name="agentId"/>, untracked, or null.</summary>
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);

    void AddCheckpoint(AgentReviewCheckpoint checkpoint);

    /// <summary>The agent's newest checkpoint, untracked, or null.</summary>
    Task<AgentReviewCheckpoint?> LatestAsync(Guid agentId, CancellationToken ct);
}
