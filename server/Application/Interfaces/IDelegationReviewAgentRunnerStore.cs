using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the project reads behind <c>DelegationReviewAgentRunner</c>'s repo-to-project mapping
/// (design 4.7). Both reads are untracked.
/// </summary>
public interface IDelegationReviewAgentRunnerStore
{
    /// <summary>The project <paramref name="id"/>, or null.</summary>
    Task<Project?> FindProjectAsync(Guid id, CancellationToken ct);

    /// <summary>Every project not archived.</summary>
    Task<List<Project>> ListLiveProjectsAsync(CancellationToken ct);
}
