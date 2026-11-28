using Antiphon.Server.Application.Dtos;

namespace Antiphon.GitApi;

/// <summary>Runs one git command in a directory. Every git runner in the repository (server, session runner, tools) is one.</summary>
public interface IGitCommandRunner
{
    Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct);
}

/// <summary>Whether a source's commits beyond a target are already on the target.</summary>
public enum GitContainment { Contained, NotContained, Unknown }

/// <summary>One checkout from <c>git worktree list --porcelain</c>.</summary>
public sealed record GitWorktree(string Path, string? Head, string? Branch, bool IsBare, bool IsDetached,
    bool IsLocked, bool IsPrunable);

/// <summary>
/// Questions about one repository or checkout, asked by what the caller wants to know rather than by git command
/// (<c>docs/test-performance-standards.md</c> R10). Implementations answer each the fastest correct way they have
/// (libgit2 in process where it can, git otherwise); the caller never sees which. Obtain one from a runner's
/// <c>Open(path)</c>, so git answers run through that runner (its environment, journal and test seams).
/// <para>
/// Errors: a command that fails in a way the question does not expect throws <see cref="GitCommandException"/>;
/// "absent" is an answer (null, false or empty), never an exception.
/// </para>
/// </summary>
public interface IGitRepository
{
    /// <summary>The repository or checkout directory this answers for.</summary>
    string Path { get; }

    /// <summary>The absolute common git directory (shared by every worktree of the repository), as git prints it.</summary>
    Task<string> CommonDirectoryAsync(CancellationToken ct);

    /// <summary>The full commit id <paramref name="reference"/> names, lower case; null when it names no commit.</summary>
    Task<string?> ResolveCommitAsync(string reference, CancellationToken ct);

    /// <summary>Whether <paramref name="ancestor"/> is <paramref name="descendant"/> or one of its ancestors.</summary>
    Task<bool> IsAncestorAsync(string ancestor, string descendant, CancellationToken ct);

    /// <summary>
    /// The tips of the named full refs that exist (refname -> lower-case object id), optionally only those whose
    /// commit <paramref name="mergedInto"/> contains. Absent refs are left out.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> RefTipsAsync(IReadOnlyCollection<string> fullRefNames, string? mergedInto,
        CancellationToken ct);

    /// <summary>Whether the checkout has no change at all: staged, unstaged, untracked or in a submodule.</summary>
    Task<bool> IsCleanAsync(CancellationToken ct);

    /// <summary>The repository's checkouts, main first, as git lists them.</summary>
    Task<IReadOnlyList<GitWorktree>> WorktreesAsync(CancellationToken ct);

    /// <summary>
    /// Whether every commit of <paramref name="source"/> beyond <paramref name="target"/> already has a patch-equivalent
    /// commit on the target. Unknown when there is a merge beyond the target or the answer cannot be read.
    /// </summary>
    Task<GitContainment> ContainsUnmergedAsync(string target, string source, CancellationToken ct);

    /// <summary>Whether a merge, rebase or am is in progress in this checkout.</summary>
    Task<bool> OperationInProgressAsync(CancellationToken ct);
}

/// <summary>A git command behind an <see cref="IGitRepository"/> question failed in a way the question does not expect.</summary>
public sealed class GitCommandException(string question, LandingGitResult result)
    : IOException($"git_{question}_failed: exit {result.ExitCode}")
{
    public string Question { get; } = question;
    public LandingGitResult Result { get; } = result;
}
