using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #232: the first-party package checkouts in a reviewer's working folder. Each is a detached worktree of the package repo's
/// mirror (or its configured local path) at the tag's commit, under <see cref="ReviewPackageSources.FolderRoot"/>. A package that
/// cannot be checked out is logged and left out: the reviewer still runs, and its pack tells it to use the listed notes instead.
/// </summary>
internal static class ReviewPackageFolders
{
    public static async Task<IReadOnlyList<(string RepoPath, string Directory)>> AddAsync(IReviewCheckout checkout, ReviewAgentSettings options,
        ReviewAgentRequest request, string folder, ILogger logger, CancellationToken ct)
    {
        var added = new List<(string, string)>();
        foreach (var package in request.PackageCheckouts ?? [])
        {
            var mirror = CliReviewAgentRunner.MirrorPath(options.MirrorRoot, package.Repo);
            var repoPath = options.FindRepo(package.Repo)?.LocalPath is { Length: > 0 } local ? local : mirror;
            if (repoPath is null)
            {
                logger.LogInformation("Review run {RunId} reviewer {Group}: the source of {Repo} was not checked out: no repo path or mirror root",
                    request.RunId, request.GroupKey, package.Repo);
                continue;
            }

            var directory = Path.Combine(folder, package.Folder.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                await checkout.AddCommitAsync(repoPath, new ReviewCheckoutRemote(package.Repo, CreateMirror: repoPath == mirror), package.Sha, directory, ct);
                added.Add((repoPath, directory));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Review run {RunId} reviewer {Group}: the source of {Repo} at {Sha} was not checked out: {Error}",
                    request.RunId, request.GroupKey, package.Repo, package.Sha, ex.Message);
            }
        }

        return added;
    }

    public static async Task RemoveAsync(IReviewCheckout checkout, IReadOnlyList<(string RepoPath, string Directory)> added, CancellationToken ct)
    {
        foreach (var (repoPath, directory) in added)
            await checkout.RemoveAsync(repoPath, directory, ct);
    }
}
