using Antiphon.Server.Application.Dtos;

namespace Antiphon.GitApi;

/// <summary>
/// <see cref="IGitRepository"/> answered with git commands through an <see cref="IGitCommandRunner"/>: what any runner
/// hands out by default, and what a faster implementation falls back to when it cannot answer. The runner itself may
/// still answer a command in process (the server's <c>LandingGit</c> does).
/// </summary>
public class GitCommandRepository(IGitCommandRunner git, string path) : IGitRepository
{
    private static readonly string[] OperationStates = ["MERGE_HEAD", "rebase-merge", "rebase-apply"];

    public string Path { get; } = path;

    protected Task<LandingGitResult> GitAsync(CancellationToken ct, params string[] arguments) =>
        git.RunAsync(Path, arguments, ct);

    public virtual async Task<string> CommonDirectoryAsync(CancellationToken ct)
    {
        var result = await GitAsync(ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (!result.Succeeded || result.Output.Trim().Length == 0) throw new GitCommandException("common_directory", result);
        return result.Output.Trim();
    }

    public virtual async Task<string?> ResolveCommitAsync(string reference, CancellationToken ct)
    {
        var result = await GitAsync(ct, "rev-parse", "--verify", "--quiet", reference + "^{commit}");
        if (result.ExitCode == 1) return null;
        if (!result.Succeeded) throw new GitCommandException("resolve_commit", result);
        var sha = result.Output.Trim();
        if (!IsObjectId(sha)) throw new GitCommandException("resolve_commit", result);
        return sha.ToLowerInvariant();
    }

    public virtual async Task<bool> IsAncestorAsync(string ancestor, string descendant, CancellationToken ct)
    {
        var result = await GitAsync(ct, "merge-base", "--is-ancestor", ancestor, descendant);
        return result.ExitCode switch
        {
            0 => true,
            1 => false,
            _ => throw new GitCommandException("ancestry", result),
        };
    }

    public virtual async Task<IReadOnlyDictionary<string, string>> RefTipsAsync(IReadOnlyCollection<string> fullRefNames,
        string? mergedInto, CancellationToken ct)
    {
        var expected = fullRefNames.ToHashSet(StringComparer.Ordinal);
        var tips = new Dictionary<string, string>(StringComparer.Ordinal);
        if (expected.Count == 0) return tips;
        var args = new List<string> { "for-each-ref", "--format=%(objectname) %(refname)" };
        if (mergedInto is not null) args.Add("--merged=" + mergedInto);
        args.AddRange(expected.Order(StringComparer.Ordinal));
        var result = await git.RunAsync(Path, args, ct);
        if (!result.Succeeded) throw new GitCommandException("ref_tips", result);
        foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ', 2);
            if (parts.Length != 2) throw new GitCommandException("ref_tips", result);
            // for-each-ref patterns also match below a name (refs/heads/a matches refs/heads/a/b): only exact names count.
            if (!expected.Contains(parts[1])) continue;
            if (!IsObjectId(parts[0])) throw new GitCommandException("ref_tips", result);
            var sha = parts[0].ToLowerInvariant();
            if (tips.TryGetValue(parts[1], out var prior) && prior != sha) throw new GitCommandException("ref_tips", result);
            tips[parts[1]] = sha;
        }
        return tips;
    }

    public virtual async Task<bool> IsCleanAsync(CancellationToken ct)
    {
        var result = await GitAsync(ct, "status", "--porcelain", "--untracked-files=all", "--ignore-submodules=none");
        if (!result.Succeeded) throw new GitCommandException("status", result);
        return result.Output.Length == 0;
    }

    public virtual async Task<IReadOnlyList<GitWorktree>> WorktreesAsync(CancellationToken ct)
    {
        var result = await GitAsync(ct, "worktree", "list", "--porcelain");
        if (!result.Succeeded) throw new GitCommandException("worktree_list", result);
        var worktrees = new List<GitWorktree>();
        GitWorktree? current = null;
        foreach (var raw in result.Output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            // Trailing whitespace trimmed, as WorktreeManager's parser did before this replaced it.
            var line = raw.TrimEnd();
            if (line.Length == 0)
            {
                if (current is not null) worktrees.Add(current);
                current = null;
                continue;
            }
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                if (current is not null) worktrees.Add(current);
                current = new GitWorktree(line[9..], null, null, false, false, false, false);
                continue;
            }
            if (current is null) continue;
            current = line switch
            {
                _ when line.StartsWith("HEAD ", StringComparison.Ordinal) => current with { Head = line[5..].ToLowerInvariant() },
                _ when line.StartsWith("branch ", StringComparison.Ordinal) => current with { Branch = line[7..] },
                "bare" => current with { IsBare = true },
                "detached" => current with { IsDetached = true },
                _ when line == "locked" || line.StartsWith("locked ", StringComparison.Ordinal) => current with { IsLocked = true },
                _ when line == "prunable" || line.StartsWith("prunable ", StringComparison.Ordinal) => current with { IsPrunable = true },
                _ => current,
            };
        }
        if (current is not null) worktrees.Add(current);
        return worktrees;
    }

    /// <summary>
    /// <c>rev-list --min-parents=2</c> for a merge beyond the target (Unknown), then <c>git cherry</c>: Contained when it
    /// marks every commit as already applied on the target, NotContained when any is not.
    /// </summary>
    public virtual async Task<GitContainment> ContainsUnmergedAsync(string target, string source, CancellationToken ct)
    {
        var merges = await GitAsync(ct, "rev-list", "--max-count=1", "--min-parents=2", $"{target}..{source}");
        if (!merges.Succeeded || !string.IsNullOrWhiteSpace(merges.Output)) return GitContainment.Unknown;
        var cherry = await GitAsync(ct, "cherry", target, source);
        if (!cherry.Succeeded) return GitContainment.Unknown;
        var lines = cherry.Output.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Any(static line => !line.StartsWith('+') && !line.StartsWith('-'))) return GitContainment.Unknown;
        return lines.Any(static line => line.StartsWith('+')) ? GitContainment.NotContained : GitContainment.Contained;
    }

    /// <summary><c>rev-parse --git-path</c> of MERGE_HEAD, rebase-merge and rebase-apply, each checked on disk.</summary>
    public virtual async Task<bool> OperationInProgressAsync(CancellationToken ct)
    {
        foreach (var state in OperationStates)
        {
            var location = await GitAsync(ct, "rev-parse", "--git-path", state);
            if (!location.Succeeded) throw new GitCommandException("operation_probe", location);
            // git prints the path relative to the checkout for a main worktree.
            var gitPath = System.IO.Path.Combine(Path, location.Output.Trim());
            if (File.Exists(gitPath) || Directory.Exists(gitPath)) return true;
        }
        return false;
    }

    private static bool IsObjectId(string text) =>
        text.Length is 40 or 64 && text.All(Uri.IsHexDigit);
}
