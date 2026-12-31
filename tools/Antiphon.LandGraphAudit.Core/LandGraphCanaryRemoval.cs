using System.Text.RegularExpressions;

namespace Antiphon.LandGraphAudit;

/// <summary>
/// Guarded removal of one recorded land-graph canary directory: the former
/// scripts/lib/land-graph-canary-removal.ps1 (Remove-RecordedCanary), with the same guards in the same order.
/// <see cref="LandGraphAuditGate"/> calls it on the kill, tool-watchdog, timeout and exception paths. The outer
/// launcher can also recover its own bounded audit by id. A successful audit exit is only the gate after
/// both passes approve. String tests are the script's: <c>.EndsWith('/')</c> and <c>.IndexOf("`n")</c> are the
/// current-culture string overloads, <c>-cnotmatch</c> is a case-sensitive regex, paths compare ordinally.
/// </summary>
internal static class LandGraphCanaryRemoval
{
    // A bounded audit uses the same unique leaf for its temp record and its sibling copy.
    // The run owns both paths. Outside writers replacing either path are unsupported.
    internal static string RecordPath(Guid id) => Path.Combine(Path.GetTempPath(), $"antiphon-landgraph-canary-{id:N}.txt");

    internal static void Recover(string repositoryRoot, Guid id)
    {
        var record = new FileInfo(RecordPath(id));
        if (!record.Exists) return; // Killed before publication, or the gate finished cleanup.
        var repo = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot)));
        if (!repo.Exists || repo.Parent is null || record.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("invalid repository or canary record");

        var expected = Path.Combine(repo.Parent.FullName, Path.GetFileNameWithoutExtension(record.Name));
        if (string.Equals(expected, repo.FullName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(File.ReadAllText(record.FullName), expected, StringComparison.Ordinal))
            throw new IOException("record does not name this audit's copy");

        // Publication precedes directory creation. The evaluator can also have removed the copy already.
        if (Path.Exists(expected))
        {
            var attributes = File.GetAttributes(expected);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("canary is not an ordinary directory");
            DeleteTree(expected, attributes);
        }
        record.Delete();
    }

    /// <summary>Guard names, as the script marked them (# guard:name), for <see cref="Remove"/>'s test seam.</summary>
    internal static readonly string[] Guards = ["repo-separator", "repo-directory", "name", "parent", "rebuilt", "repo-root"];

    /// <param name="recordPath">The canary record file the evaluator wrote (one line, the canary directory).</param>
    /// <param name="repositoryRoot">The audited repository; the canary must be its sibling.</param>
    /// <param name="stderr">Receives "canary delete failed: ..." when the delete itself fails.</param>
    /// <param name="disabledGuard">Tests only: skips the one named guard, to prove each guard is necessary.</param>
    internal static void Remove(string? recordPath, string? repositoryRoot, TextWriter stderr, string? disabledGuard = null)
    {
        bool Guard(string name) => !string.Equals(disabledGuard, name, StringComparison.Ordinal);
        recordPath ??= "";
        repositoryRoot ??= "";
        if (string.IsNullOrWhiteSpace(recordPath)) return;
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return;
        // GetDirectoryName("repo/") is the repository, so a trailing separator would
        // treat a canary-named directory inside the repo as a sibling of it.
        if (Guard("repo-separator") && (EndsWith(repositoryRoot, "/") || EndsWith(repositoryRoot, "\\"))) return;
        if (Guard("repo-directory") && !Directory.Exists(repositoryRoot)) return;
        if (!File.Exists(recordPath)) return;
        var recordedRaw = PsNet.Call("ReadAllText", 1, () => File.ReadAllText(recordPath));
        if (Ps.IndexOf(recordedRaw, "\n") >= 0 || Ps.IndexOf(recordedRaw, "\r") >= 0) return;
        var recorded = recordedRaw.Trim();
        if (string.IsNullOrWhiteSpace(recorded)) return;
        var hasTrailingSeparator = EndsWith(recorded, "/") || EndsWith(recorded, "\\");
        var stripped = recorded.TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(stripped)) return;
        var strippedFull = PsNet.Call("GetFullPath", 1, () => Path.GetFullPath(stripped));
        var name = Path.GetFileName(strippedFull);
        if (Guard("name") && !Regex.IsMatch(name, @"\Aantiphon-landgraph-canary-[0-9a-f]{32}\z")) return;
        var parent = Path.GetDirectoryName(strippedFull);
        var expectedParent = PsNet.Call("GetFullPath", 1, () => Path.GetFullPath(Path.GetDirectoryName(repositoryRoot) ?? ""));
        if (Guard("parent") && !string.Equals(parent, expectedParent, StringComparison.Ordinal)) return;
        var roundTrip = PsNet.Call("GetFullPath", 1, () => Path.GetFullPath(Path.Combine(parent ?? "", name)));
        if (Guard("rebuilt") && (hasTrailingSeparator || !string.Equals(strippedFull, roundTrip, StringComparison.Ordinal))) return;
        if (Guard("repo-root") && string.Equals(strippedFull, PsNet.Call("GetFullPath", 1, () => Path.GetFullPath(repositoryRoot)), StringComparison.Ordinal)) return;
        if (!Directory.Exists(strippedFull)) return;
        try
        {
            PsNet.Call("Delete", 2, () => DeleteOwnedDirectory(strippedFull));
        }
        catch (AuditRefusal failed)
        {
            stderr.WriteLine("canary delete failed: " + failed.Message);
        }
    }

    internal static void DeleteOwnedDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path);
            return;
        }
        DeleteTree(path, attributes);
    }

    private static void DeleteTree(string path, FileAttributes attributes)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Windows can leave the read-only entries of a partially deleted tree.
            // Clear attributes only on ordinary entries inside the owned directory.
            DeleteReadOnlyTree(path, attributes);
        }
    }

    private static void DeleteReadOnlyTree(string path, FileAttributes attributes)
    {
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        if ((attributes & FileAttributes.ReparsePoint) == 0)
        {
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            if (isDirectory)
                foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                    DeleteReadOnlyTree(entry, File.GetAttributes(entry));
        }

        if (isDirectory) Directory.Delete(path);
        else File.Delete(path);
    }

    /// <summary><c>$text.EndsWith('x')</c>: the string overload, current culture.</summary>
    private static bool EndsWith(string text, string value) => text.EndsWith(value, StringComparison.CurrentCulture);
}
