using System.Buffers;
using System.Text;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    /// <summary>For tests: called between the loose folders and packed-refs of a listing.</summary>
    internal static readonly AsyncLocal<Action?> BetweenLooseAndPacked = new();

    /// <summary>
    /// The names under the literal patterns (every ref for none), so that a caller asking for a few refs does not open
    /// every ref of the repository: the loose folders the patterns reach, then one pass over packed-refs. With each name
    /// its id in packed-refs, or null for a loose ref, whose file is still to be read. A name counts when it starts with
    /// a pattern (what git walks for it), and where the file system ignores case when it does so in any case.
    /// <para>Null is "git answers": a pattern outside refs/ or not ASCII, a link in the refs folder, a packed-refs line
    /// of another shape, a file or folder that cannot be read, a linked worktree with refs of its own under a pattern
    /// that can reach them, or two names that differ only in case where the file system ignores it (there libgit2 reads
    /// one through the other's loose file, while git keeps both values apart). A name outside the patterns even when
    /// case is ignored cannot share a loose file with one inside them, so it is not looked at.</para>
    /// <para>Nothing is kept between calls: a rewritten ref can leave its folder's and packed-refs' times unchanged.</para>
    /// </summary>
    private static Dictionary<string, string?>? RefNamesUnder(Repository repo, IReadOnlyList<string> patterns, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var gitDir = repo.Info.Path;
        if (patterns.Any(p => !p.StartsWith("refs/", StringComparison.Ordinal) || p.Any(c => c > 0x7f))
            || CommonDirectory(gitDir) is not { } common)
            return null;
        // Sorted, without a pattern another one is a prefix of: then only the nearest pattern at or before a name can start it.
        var prefixes = new List<string>();
        foreach (var pattern in patterns.DefaultIfEmpty("refs/").Order(StringComparer.FromComparison(comparison)))
            if (prefixes.Count == 0 || !pattern.StartsWith(prefixes[^1], comparison)) prefixes.Add(pattern);
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            if (prefixes.Any(ReachesPerWorktreeRefs) && File.Exists(Path.Combine(gitDir, "commondir"))
                && Directory.Exists(Path.Combine(gitDir, "refs"))
                && Directory.EnumerateFiles(Path.Combine(gitDir, "refs"), "*", SearchOption.AllDirectories).Any()) return null;
            // Loose first, as git reads them: pack-refs writes packed-refs before it deletes the loose file.
            if (!Loose(new DirectoryInfo(Path.Combine(common, "refs")), "refs/")) return null;
            BetweenLooseAndPacked.Value?.Invoke();
            if (!Packed(Path.Combine(common, "packed-refs"))) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
        return ignoreCase && names.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count ? null : names;

        bool ReachesPerWorktreeRefs(string prefix) => new[] { "refs/worktree/", "refs/bisect/", "refs/rewritten/" }
            .Any(own => own.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || prefix.StartsWith(own, StringComparison.OrdinalIgnoreCase));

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

        // A reparse point that is no link (a deduplicated or cloud file) is a plain ref.
        static bool IsLink(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null;

        bool Loose(DirectoryInfo folder, string prefix)
        {
            if (IsLink(folder)) return false;
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos("*", EveryEntry))
                {
                    // git and libgit2 skip both.
                    if (entry.Name.StartsWith('.') || entry.Name.EndsWith(".lock", StringComparison.Ordinal)) continue;
                    var name = prefix + entry.Name;
                    var directory = entry is DirectoryInfo;
                    if (directory) name += "/";
                    if (!Wanted(name) && !(directory && prefixes.Any(p => p.StartsWith(name, comparison)))) continue;
                    if (directory ? !Loose((DirectoryInfo)entry, name) : IsLink(entry)) return false;
                    if (!directory) names.Add(name, null);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // None, or git removed it when it became empty. Any other error is git's to report.
            }
            return true;
        }

        bool Packed(string path)
        {
            FileStream stream;
            // Shared for delete/replace, as in HasPackedReplaceRefs. Only a missing file is an empty one: File.Exists
            // would also say no to one that cannot be read, and every packed ref would be missing from the answer.
            try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
            using (stream)
            {
                var length = checked((int)stream.Length);
                // A megabyte in a large repository: rented, not a new large object for every listing.
                var bytes = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    stream.ReadExactly(bytes, 0, length);
                    return PackedNames(bytes.AsSpan(0, length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bytes);
                }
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
                if (line.Length > 0 && line[^1] == (byte)'\r') return false;
                if (line.Length > 0 && line[0] is (byte)'#' or (byte)'^') continue;
                // <40 hex> <name>
                if (line.Length is < 42 or > 41 + 512 || line[40] != (byte)' ' || !IsLowerHexId(line[..40])) return false;
                var name = text[..Encoding.UTF8.GetChars(line[41..], text)];
                // A loose ref of that name is the newer value.
                if (Wanted(name)) names.TryAdd(name.ToString(), Encoding.ASCII.GetString(line[..40]));
            }
            return true;
        }
    }

    private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = false, MatchType = MatchType.Simple };
}
