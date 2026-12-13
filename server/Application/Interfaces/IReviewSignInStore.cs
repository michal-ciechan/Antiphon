namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the reviewed-repository read behind <c>ReviewSignInService</c>.</summary>
public interface IReviewSignInStore
{
    /// <summary>The distinct repositories of GitHub review subjects, untracked, in no particular order.</summary>
    Task<List<string>> ListReviewedGitHubReposAsync(CancellationToken ct);

    /// <summary>
    /// GitHub #243: the name each of <paramref name="keys"/> (provider repository keys) was last reviewed under, for the keys a GitHub
    /// review subject carries; a key with none is left out.
    /// </summary>
    Task<Dictionary<string, string>> GitHubRepoNamesAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        Task.FromResult(new Dictionary<string, string>(StringComparer.Ordinal));
}
