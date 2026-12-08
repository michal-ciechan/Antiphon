namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the reviewed-repository read behind <c>ReviewSignInService</c>.</summary>
public interface IReviewSignInStore
{
    /// <summary>The distinct repositories of GitHub review subjects, untracked, in no particular order.</summary>
    Task<List<string>> ListReviewedGitHubReposAsync(CancellationToken ct);
}
