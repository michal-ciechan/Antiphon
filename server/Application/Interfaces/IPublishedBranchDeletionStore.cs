using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the landing and runner reads behind <c>PublishedBranchDeletionService</c>, and the
/// event it stages. Landings are tracked and saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IPublishedBranchDeletionStore
{
    /// <summary>
    /// Active Landed or AlreadyPresent landings confirmed after <paramref name="cutoff"/> whose branch deletion is None,
    /// Deferred or Deleting, tracked, by confirmation time then id.
    /// </summary>
    Task<List<AgentTaskLanding>> ListCandidatesAsync(DateTime cutoff, CancellationToken ct);

    /// <summary>
    /// The distinct runner ids of the owner task and of every task on one of <paramref name="branchNames"/> (untracked).
    /// </summary>
    Task<List<string>> ListRunnerIdsAsync(Guid ownerTaskId, string[] branchNames, CancellationToken ct);

    /// <summary>Stages a task event for the next save.</summary>
    void AddEvent(AgentTaskEvent taskEvent);
}
