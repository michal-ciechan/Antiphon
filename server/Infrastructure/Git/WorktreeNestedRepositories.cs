using System.Collections.Immutable;
using System.IO.Enumeration;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>Filesystem-only census; stops at recognized repository boundaries without running private Git.</summary>
internal static class WorktreeNestedRepositories
{
    public static ImmutableArray<string> Find(string root, bool bareOnly = false) => Find(root, bareOnly, out _);

    /// <param name="linked">Whether any listed entry is a link. Nothing below a nested repository is listed.</param>
    public static ImmutableArray<string> Find(string root, bool bareOnly, out bool linked)
    {
        linked = false;
        var repositories = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            // Never follow a directory link, including one swapped in since its parent was listed.
            var attributes = Attributes(directory);
            if (attributes is null) continue;
            if (attributes.Value.HasFlag(FileAttributes.ReparsePoint)) { linked = true; continue; }
            // One listing answers both questions: which markers are here, and which directories are below.
            var entries = List(directory);
            var outer = LandingGit.PathsEqual(directory, root);
            if (!outer)
            {
                // A .git entry is the existing nested-worktree boundary. Its private
                // worktree may contain HEAD (V-9), or another bare repository (V-10).
                // Another case of the name is one only where the volume answers .git with it.
                if (entries.Exists(e => e.Name == ".git" || IsGit(e) && HasGitMarker(directory)))
                {
                    if (!bareOnly) repositories.Add(Relative(root, directory));
                    continue;
                }
                if (bareOnly ? IsStrictBare(entries) : entries.Exists(IsHead))
                {
                    repositories.Add(Relative(root, directory));
                    continue;
                }
            }
            foreach (var entry in entries)
            {
                // The outer checkout's administrative entry is not a nested repository.
                if (outer && IsGit(entry)) continue;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) linked = true;
                else if ((entry.Attributes & FileAttributes.Directory) != 0) pending.Push(Path.Combine(directory, entry.Name));
            }
        }
        return [.. repositories];
    }

    private readonly record struct Entry(string Name, FileAttributes Attributes);

    // The listing carries each entry's own attributes (a link's, never its target's) on every system. A directory that
    // cannot be listed throws, as an unreadable attribute does.
    private static List<Entry> List(string directory) => [.. new FileSystemEnumerable<Entry>(directory,
        (ref FileSystemEntry entry) => new(entry.FileName.ToString(), entry.Attributes), WorktreeNoFollowDelete.ListOnly)];

    // Any marker is preservation evidence, including a gitdir file or a reparse entry.
    // Unknown/access errors propagate; File.Exists would turn them into false absence.
    public static bool HasMarker(string directory) =>
        HasGitMarker(directory) || HasHeadPreservationMarker(directory);

    private static bool HasGitMarker(string directory) =>
        Attributes(Path.Combine(directory, ".git")) is not null;

    // Bare administration lives directly in the directory (HEAD, objects/, refs/).
    // HEAD alone is ambiguous, so preserve even damaged layouts and case twins. Do not
    // read private config, follow an administrative link, or execute private Git.
    private static bool HasHeadPreservationMarker(string directory) =>
        WorktreeNoFollowDelete.Names(directory)
            .Any(entry => Path.GetFileName(entry).Equals("HEAD", StringComparison.OrdinalIgnoreCase));

    private static bool IsGit(Entry entry) => entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase);

    private static bool IsHead(Entry entry) => entry.Name.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

    // Proof uses the complete exposed layout, separately from cleanup's conservative
    // HEAD-only evidence (V-7 / V-11). Inspect entry kinds without following links.
    private static bool IsStrictBare(List<Entry> entries)
    {
        bool Has(string name, bool directory) => entries.Exists(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            && ((e.Attributes & FileAttributes.Directory) != 0) == directory);
        return Has("HEAD", directory: false) && Has("objects", directory: true) && Has("refs", directory: true);
    }

    public static void ThrowIfRepository(string directory, string? root)
    {
        if (root is not null && !LandingGit.PathsEqual(directory, root) && HasMarker(directory))
            throw new NestedRepositoryPreservedException([Relative(root, directory)]);
    }

    /// <summary>
    /// The question the delete repeats before each child of a directory whose listing had no marker: has one appeared
    /// since? It asks for the two names instead of listing the directory again, so a folder of n files is not listed n
    /// times. A marker in another letter case on a case-sensitive volume is left to <see cref="ThrowIfRepository"/> after
    /// the children: nothing the listing did not name is ever unlinked, so it is still there to be found.
    /// </summary>
    public static void ThrowIfMarkerAppeared(string directory, string? root)
    {
        if (root is not null && !LandingGit.PathsEqual(directory, root)
            && (Appeared(".git") || Appeared("HEAD")))
            throw new NestedRepositoryPreservedException([Relative(root, directory)]);
        bool Appeared(string marker) => WorktreeNoFollowDelete.ReadMarkerAttributes(Path.Combine(directory, marker)) is not null;
    }

    private static string Relative(string root, string directory) =>
        Path.GetRelativePath(root, directory).Replace(Path.DirectorySeparatorChar, '/') + "/";

    private static FileAttributes? Attributes(string path) => WorktreeNoFollowDelete.ReadPathAttributes(path);
}

internal sealed class NestedRepositoryPreservedException(ImmutableArray<string> paths)
    : IOException("ignored_content_preserved")
{
    public ImmutableArray<string> Paths { get; } = paths;
}
