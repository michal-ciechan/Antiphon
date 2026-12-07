using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the candidate read behind <c>LandRecoveryWitnessFinder</c>.</summary>
public interface ILandRecoveryWitnessStore
{
    /// <summary>
    /// The task's other land requests (every id but <paramref name="currentId"/>) that expected the same source sha,
    /// untracked.
    /// </summary>
    Task<List<AgentTaskLandRequest>> ListOtherRequestsAsync(Guid taskId, Guid currentId, string expectedSourceSha,
        CancellationToken ct);
}
