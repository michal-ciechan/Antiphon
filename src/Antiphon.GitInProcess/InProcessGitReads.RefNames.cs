using System.Buffers;
using System.Text;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    // Read from the linked worktree's own git dir, not from the common refs folder.
    private static readonly string[] PerWorktreeRefs = ["refs/worktree/", "refs/bisect/", "refs/rewritten/"];

    /// <summary>
    /// The names under the literal patterns, so that a caller asking for a few refs does not make libgit2 open every
    /// ref of the repository: the loose folders the patterns reach, then one pass over packed-refs. Names only; each
    /// value is still read by libgit2. A name counts when it starts with a pattern (what git walks for it), and where
    /// the file system ignores case when it does so in any case.
    /// <para>Null is "list every ref instead": a pattern that can reach per-worktree refs, a link in the refs folder, a
    /// packed-refs line of another shape, an unreadable file, or two names that differ only in case where the file
    /// system ignores it (<see cref="ForEachRef"/> leaves those to git). A name outside the patterns even when case is
    /// ignored cannot share a loose file with one inside them, so it is not looked at.</para>
    /// <para>Nothing is kept between calls: a rewritten ref can leave its folder's and packed-refs' times unchanged.</para>
    /// </summary>
    private static HashSet<string>? RefNamesUnder(Repository repo, IReadOnlyList<string> patterns, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (patterns.Count == 0 || patterns.Any(p => !p.StartsWith("refs/", StringComparison.Ordinal) || p.Any(c => c > 0x7f)
                || PerWorktreeRefs.Any(w => w.StartsWith(p, StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith(w[..^1], StringComparison.OrdinalIgnoreCase)))
            || CommonDirectory(repo.Info.Path) is not { } common)
            return null;
        // Sorted, without a pattern another one is a prefix of: then only the nearest pattern at or before a name can start it.
        var prefixes = new List<string>();
        foreach (var pattern in patterns.Order(StringComparer.FromComparison(comparison)))
            if (prefixes.Count == 0 || !pattern.StartsWith(prefixes[^1], comparison)) prefixes.Add(pattern);
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // Loose first, as git reads them: pack-refs writes packed-refs before it deletes the loose file.
            if (!Loose(new DirectoryInfo(Path.Combine(common, "refs")), "refs/") || !Packed(Path.Combine(common, "packed-refs"))) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
        return ignoreCase && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count ? null : names;

        bool Wanted(ReadOnlySpan<char> name)
        {
            int low = 0, high = prefixes.Count - 1;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (prefixes[middle].AsSpan().CompareTo(name, comparison) <= 0) low = middle + 1;
                else high = middle - 1;
            }
            return high >= 0 && name.StartsWith(prefixes[high], comparison);
        }

        bool Loose(DirectoryInfo folder, string prefix)
        {
            if (!folder.Exists) return true;
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            foreach (var entry in folder.EnumerateFileSystemInfos("*", EveryEntry))
            {
                // git and libgit2 skip both.
                if (entry.Name.StartsWith('.') || entry.Name.EndsWith(".lock", StringComparison.Ordinal)) continue;
                var name = prefix + entry.Name;
                var directory = entry is DirectoryInfo;
                if (directory) name += "/";
                if (!Wanted(name) && !(directory && prefixes.Any(p => p.StartsWith(name, comparison)))) continue;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (!directory) names.Add(name);
                else if (!Loose((DirectoryInfo)entry, name)) return false;
            }
            return true;
        }

        bool Packed(string path)
        {
            if (!File.Exists(path)) return true;
            // Shared for delete/replace, as in HasPackedReplaceRefs.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            // A megabyte in a large repository: rented, not a new large object for every listing.
            var bytes = ArrayPool<byte>.Shared.Rent(checked((int)stream.Length));
            try
            {
                var length = (int)stream.Length;
                stream.ReadExactly(bytes, 0, length);
                return PackedNames(bytes.AsSpan(0, length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }

        bool PackedNames(ReadOnlySpan<byte> rest)
        {
            Span<char> text = stackalloc char[512];
            while (rest.Length > 0)
            {
                var end = rest.IndexOf((byte)'\n');
                if (end < 0) return false;
                var line = rest[..end];
                rest = rest[(end + 1)..];
                if (line.Length > 0 && line[0] is (byte)'#' or (byte)'^') continue;
                // <40 hex> <name>
                if (line.Length is < 42 or > 41 + 512 || line[40] != (byte)' ' || line[^1] == (byte)'\r') return false;
                var name = text[..Encoding.UTF8.GetChars(line[41..], text)];
                if (Wanted(name)) names.Add(name.ToString());
            }
            return true;
        }
    }

    private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = false, MatchType = MatchType.Simple };
}
