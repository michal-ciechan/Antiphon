using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// <see cref="IReviewIntakeGit"/> over <see cref="GitWorkspaceService"/> (its process gate, timeout and
/// in-process reads): no process is started here, and every argument is its own argv entry, never a
/// shell line.
/// </summary>
public sealed class ReviewIntakeGit(GitWorkspaceService git) : IReviewIntakeGit
{
    private const string OriginHead = "refs/remotes/origin/HEAD";

    public async Task<IReadOnlyList<ReviewIntakeCheckout>> ListCheckoutsAsync(string repoPath, CancellationToken ct)
    {
        if (!Directory.Exists(repoPath))
            return [];
        var worktrees = await git.ListWorktreesAsync(repoPath, ct);
        return worktrees.Select(w => new ReviewIntakeCheckout(w.Path, w.IsDetached ? null : w.Branch, w.IsMain)).ToList();
    }

    public async Task<string?> GetOriginDefaultRefAsync(string repoPath, CancellationToken ct)
    {
        var (code, stdout, _) = await git.RunAsync(repoPath, ct, "symbolic-ref", "--quiet", "--short", OriginHead);
        var target = stdout.Trim();
        if (code == 0 && target.Length > 0 && await git.ResolveCommitAsync(repoPath, target, ct) is not null)
            return target;
        foreach (var candidate in new[] { "origin/master", "origin/main" })
        {
            if (await git.ResolveCommitAsync(repoPath, $"refs/remotes/{candidate}", ct) is not null)
                return candidate;
        }

        return null;
    }

    public Task<string?> GetHeadShaAsync(string checkoutPath, CancellationToken ct) => git.GetHeadShaAsync(checkoutPath, ct);

    public async Task<int?> CountUncommittedFilesAsync(string checkoutPath, CancellationToken ct) =>
        await git.GetWorkingTreeCountsAsync(checkoutPath, ct) is { } counts ? counts.Changed + counts.Untracked : null;

    public async Task<bool> BranchExistsAsync(string repoPath, string branch, CancellationToken ct) =>
        await git.ResolveCommitAsync(repoPath, $"refs/heads/{branch}", ct) is not null;

    /// <summary><c>git log --oneline</c> lines are <c>&lt;short sha&gt; &lt;subject&gt;</c>: the sha is dropped.</summary>
    public async Task<IReadOnlyList<string>> ListCommitSubjectsAsync(string repoPath, string baseRef, string headRef, int limit, CancellationToken ct)
    {
        var lines = await git.LogOnelineAsync(repoPath, baseRef, headRef, limit, since: null, ct) ?? [];
        return lines.Select(line => line.IndexOf(' ') is > 0 and var space ? line[(space + 1)..].Trim() : line).ToList();
    }
}
