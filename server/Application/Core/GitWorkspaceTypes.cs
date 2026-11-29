namespace Antiphon.Server.Application.Services;

public enum GitFileStatus
{
    None = 0,
    Modified = 1,
    Added = 2,
    Deleted = 3,
    Renamed = 4,
    Untracked = 5,
}

/// <summary>
/// What a candidate .gitignore pattern would catch, split by what git will actually do about it.
/// </summary>
/// <param name="Disappears">Untracked paths that would leave the file listing.</param>
/// <param name="TrackedMatches">
/// Tracked paths the pattern covers. These do NOT disappear — gitignore has no effect on tracked
/// files — so a dialog that lumped them in with the rest would promise something git will not do.
/// </param>
public sealed record IgnoreMatchSets(
    IReadOnlyList<string> Disappears,
    IReadOnlyList<string> TrackedMatches)
{
    public static readonly IgnoreMatchSets Empty = new([], []);
}

public sealed record GitChange(string Path, GitFileStatus Status, string? OldPath);

public enum RepositoryInspection { Worktree, NotWorktree, Unavailable }

public sealed record GitStrictList<T>(bool Succeeded, IReadOnlyList<T> Items, int ExitCode, string? Error = null);

public sealed record GitCommit(string Sha, string ShortSha, string Author, DateTime Date, string Subject);

public sealed record WorkingTreeCounts(int Changed, int Untracked);

public sealed record GitIgnoreMatch(string Path, string Source, int Line, string Pattern)
{
    public string Rule => $"{Source}:{Line}:{Pattern}";
}

public sealed record UpstreamSnapshot(bool Succeeded, string? Ref, string? Sha);

public sealed record GitTrailer(string Key, string Value);

public static class GitTrailers
{
    /// <summary>Exactly one occurrence of the key (case-insensitive), and its value ordinal-equal.</summary>
    public static bool HasExactTrailer(IReadOnlyList<GitTrailer> trailers, string key, string value)
    {
        var matches = trailers.Where(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && matches[0].Value == value;
    }
}
