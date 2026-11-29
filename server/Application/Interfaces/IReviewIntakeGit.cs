namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// What the "New review" text box reads from git about a local folder (<c>ReviewIntakeResolver</c>):
/// the checkouts of a configured repository, origin's default branch, the uncommitted files and the
/// commit subjects of a range. Read-only. A caller passes only a path from <c>Review:CodeHosts:Repos</c>
/// or a checkout path this interface returned for one, never a path a person typed. The implementation
/// is <c>Infrastructure/Git/ReviewIntakeGit</c> over <c>GitWorkspaceService</c>; the seam lets tests
/// answer without a repository.
/// </summary>
public interface IReviewIntakeGit
{
    /// <summary>
    /// The checkouts of the repository at <paramref name="repoPath"/>: its main checkout and every linked
    /// worktree, main first. Empty when the path is missing or is not a git repository.
    /// </summary>
    Task<IReadOnlyList<ReviewIntakeCheckout>> ListCheckoutsAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// Origin's default branch as a remote-tracking ref: the target of <c>origin/HEAD</c>, else
    /// <c>origin/master</c>, else <c>origin/main</c>. Null when the repository has none of them.
    /// </summary>
    Task<string?> GetOriginDefaultRefAsync(string repoPath, CancellationToken ct);

    /// <summary>The commit checked out at <paramref name="checkoutPath"/>, or null when there is none.</summary>
    Task<string?> GetHeadShaAsync(string checkoutPath, CancellationToken ct);

    /// <summary>Changed plus untracked files in the checkout, or null when git could not answer (a bare repository).</summary>
    Task<int?> CountUncommittedFilesAsync(string checkoutPath, CancellationToken ct);

    /// <summary>True when <paramref name="branch"/> is a local branch (<c>refs/heads/…</c>) of the repository.</summary>
    Task<bool> BranchExistsAsync(string repoPath, string branch, CancellationToken ct);

    /// <summary>The subjects of the commits on <c>baseRef..headRef</c>, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<string>> ListCommitSubjectsAsync(string repoPath, string baseRef, string headRef, int limit, CancellationToken ct);
}

/// <summary>One checkout of a repository. <see cref="Branch"/> is null when its HEAD is detached.</summary>
public sealed record ReviewIntakeCheckout(string Path, string? Branch, bool IsMain);
