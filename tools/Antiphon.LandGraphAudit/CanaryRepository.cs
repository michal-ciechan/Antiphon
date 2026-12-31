using System.Text;
using System.Diagnostics;

namespace Antiphon.LandGraphAudit;

/// <summary>A disposable byte copy. Writes never share data with the source tree.</summary>
internal sealed class CanaryRepository : IDisposable
{
    private const string Canary = "antiphon-c1483-canary";
    private const string AddedDocumentation = "docs/c1483-canary/canary.md";
    internal const string DirectoryPrefix = "antiphon-landgraph-canary-";

    // Preserve ancestor configuration discovery (.editorconfig/.globalconfig, SDK searches).
    // A temporary directory under a different parent changes more than documentation.
    private CanaryRepository(string repo)
    {
        _repo = repo;
        if (Reservation is { } run)
        {
            Root = run.Copy;
            return;
        }
        Root = Path.Combine(
            Path.GetDirectoryName(repo) ?? throw new IOException("repository has no parent for canary evaluation"),
            DirectoryPrefix + Guid.NewGuid().ToString("N"));
        if (Path.Exists(Root)) throw new IOException("canary directory already exists");
    }

    private readonly string _repo;

    // The copy set: tracked and untracked-not-ignored files plus docs/**/*.md, as Git or '/' paths.
    private HashSet<string> _copied = new(StringComparer.Ordinal);

    public string Root { get; }

    // A phase deadline can return with copy workers still unwinding. Keep the handle rooted until
    // process exit so only the gate or recovery can remove a bounded run's copy after the last writer.
    private static (string Copy, FileStream Writer)? Reservation;

    // Unbounded evaluations publish the original single-path record themselves.
    private static string? RecordPath;

    internal static void SetRecord(string repo, string path)
    {
        RecordPath = Path.GetFullPath(path);
        var stem = Path.GetFileNameWithoutExtension(RecordPath);
        if (!IsCanaryDirectoryName(stem)) return;

        var run = new LandGraphCanaryRemoval.Run(repo, Guid.ParseExact(stem[DirectoryPrefix.Length..], "N"));
        Reservation = (run.Copy, run.TakeForEvaluation());
    }

    // Set until Dispose. A kill skips Dispose; the process-exit hook and the script both use this path.
    private static string? ActiveRoot;
    private static volatile bool Cancelled;

    public static CanaryRepository Create(string repo, string[] tracked, TextWriter? timings)
    {
        Cancelled = false;
        var copy = new CanaryRepository(repo);
        ActiveRoot = copy.Root;
        Publish(copy.Root);
        try
        {
            var started = Stopwatch.GetTimestamp();
            Directory.CreateDirectory(copy.Root);
            var untracked = TargetPins.ListFiles(repo, untracked: true);
            // Ignored Markdown is still skippable input. Do not follow directory links while
            // enumerating; their tracked link entries are copied separately and rebased below.
            var documentation = new List<string>();
            var docs = Path.Combine(repo, "docs");
            if (Directory.Exists(docs))
                foreach (var file in Directory.EnumerateFiles(docs, "*", new EnumerationOptions
                         { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
                    if (file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                        documentation.Add(Path.GetRelativePath(repo, file));
            var files = CanaryEntries.Build(tracked.Concat(untracked), documentation, Path.DirectorySeparatorChar);
            // A case-insensitive file system resolves another spelling to the same copied file.
            copy._copied = OperatingSystem.IsWindows() ? new HashSet<string>(files, StringComparer.OrdinalIgnoreCase) : files;
            var rewriteOrdinarySource = CopyRaceRewrite(repo);

            var rootPrefix = copy.Root + Path.DirectorySeparatorChar;
            var options = new ParallelOptions { MaxDegreeOfParallelism = SolutionAudit.WorkerLimit };
            var paths = files.Where(path => !path.Equals("README.md", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).ToArray();
            var inventoried = Stopwatch.GetTimestamp();
            var entries = new CopyEntry[paths.Length];
            Parallel.For(0, paths.Length, options, i =>
            {
                if (Cancelled) throw new IOException("canary copy cancelled");
                var relative = paths[i];
                var source = Path.Combine(repo, relative);
                var destination = Path.GetFullPath(Path.Combine(copy.Root, relative));
                if (!destination.StartsWith(rootPrefix, StringComparison.Ordinal))
                    throw new IOException("canary path outside repository: " + relative);
                var skippable = relative.Replace('\\', '/').StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
                                && relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
                var target = !skippable && (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0
                    ? new FileInfo(source).LinkTarget : null;
                entries[i] = new CopyEntry(source, destination, skippable, target);
            });
            var classified = Stopwatch.GetTimestamp();
            var prepared = new HashSet<string>(StringComparer.Ordinal);
            void PrepareParent(string destination)
            {
                var parent = Path.GetDirectoryName(destination)!;
                if (!prepared.Add(parent)) return;
                var real = SolutionAudit.RealPath(parent);
                if (real != copy.Root && !real.StartsWith(rootPrefix, StringComparison.Ordinal))
                    throw new IOException("canary destination escapes through a link: " + destination);
                Directory.CreateDirectory(parent);
            }

            var ordinary = new List<CopyEntry>();
            void CopyOrdinary()
            {
                // This batch only creates new leaves. Prepare each parent once before workers
                // write, and join the workers before adding another link. Existing directories
                // cannot be replaced by our link creations. Outside writes are unsupported.
                foreach (var entry in ordinary)
                    PrepareParent(entry.Destination);
                Parallel.ForEach(ordinary, options, entry =>
                {
                    if (Cancelled) throw new IOException("canary copy cancelled");
                    if (entry.Skippable) { WriteCanary(entry.Destination); return; }
                    rewriteOrdinarySource?.Invoke(entry.Source);
                    if ((File.GetAttributes(entry.Source) & FileAttributes.ReparsePoint) != 0
                        && new FileInfo(entry.Source).LinkTarget is not null)
                        throw new IOException("canary source became a link: " + entry.Source);
                    File.Copy(entry.Source, entry.Destination);
                });
                ordinary.Clear();
            }

            foreach (var entry in entries)
            {
                if (Cancelled) throw new IOException("canary copy cancelled");
                var (source, destination, _, target) = entry;
                if (target is null) { ordinary.Add(entry); continue; }
                CopyOrdinary();
                PrepareParent(destination);
                if (Path.IsPathRooted(target) && (target == repo || target.StartsWith(repo + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                    target = copy.Root + target[repo.Length..];
                if (Directory.Exists(source)) Directory.CreateSymbolicLink(destination, target);
                else File.CreateSymbolicLink(destination, target);
            }
            CopyOrdinary();
            if (!copy._copied.Contains(AddedDocumentation))
            {
                var added = Path.Combine(copy.Root, AddedDocumentation);
                PrepareParent(added);
                WriteCanary(added);
            }
            timings?.WriteLine(FormattableString.Invariant(
                $"copy-timing: entries={entries.Length} inventory_ms={Stopwatch.GetElapsedTime(started, inventoried).TotalMilliseconds:F1} classify_ms={Stopwatch.GetElapsedTime(inventoried, classified).TotalMilliseconds:F1} write_ms={Stopwatch.GetElapsedTime(classified).TotalMilliseconds:F1}"));
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    private readonly record struct CopyEntry(string Source, string Destination, bool Skippable, string? LinkTarget);

    /// <summary>
    /// True only for a git-ignored repository file: an existing ordinary file inside the repository,
    /// reached through no link, that the copy set does not hold (an E2E run's TestOutput/ under a
    /// default None glob). The canary never holds such a file, so its own item row is missing from
    /// the canary pass by construction. A link, a path outside the repository, a missing path or a
    /// copied file is false, and its missing row still refuses.
    /// </summary>
    public bool IsIgnoredRepositoryFile(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return false;
        var full = Path.GetFullPath(Path.DirectorySeparatorChar == '/' ? fullPath.Replace('\\', '/') : fullPath);
        if (!full.StartsWith(_repo + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        var relative = Path.GetRelativePath(_repo, full);
        if (_copied.Contains(relative.Replace(Path.DirectorySeparatorChar, '/'))) return false;
        if (!File.Exists(full) || File.Exists(Path.Combine(Root, relative))) return false;
        // No component below the repository root may be a link (a file link, or a directory link
        // or junction that leads outside the repository).
        var current = _repo;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    internal static void CancelCopy() => Cancelled = true;

    // Witness seam for the worker re-check. A temp fixture names one ordinary source to
    // replace with a link after classification and before that re-check. Repositories
    // outside the temp path are never read, and a missing marker does nothing.
    private const string CopyRaceMarkerName = ".antiphon-landgraph-copy-race";

    private static Action<string>? CopyRaceRewrite(string repo)
    {
        if (!repo.StartsWith(Path.GetTempPath(), StringComparison.Ordinal)) return null;
        var marker = Path.Combine(repo, CopyRaceMarkerName);
        if (!File.Exists(marker)) return null;
        var spec = File.ReadAllText(marker).Trim();
        var bar = spec.IndexOf('|');
        if (bar <= 0 || bar == spec.Length - 1) return null;
        var relative = spec[..bar].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var linkTarget = spec[(bar + 1)..].Trim();
        var expected = Path.GetFullPath(Path.Combine(repo, relative));
        return source =>
        {
            if (!string.Equals(Path.GetFullPath(source), expected, StringComparison.Ordinal)) return;
            File.Delete(source);
            File.CreateSymbolicLink(source, linkTarget);
        };
    }

    /// <summary>Removes the live canary. A second call is a no-op once the directory is gone.</summary>
    internal static void DeleteActive()
    {
        var root = ActiveRoot;
        if (string.IsNullOrEmpty(root)) return;
        DeleteRoot(root);
    }

    internal static bool IsCanaryDirectoryName(string name)
    {
        if (name.Length != DirectoryPrefix.Length + 32 || !name.StartsWith(DirectoryPrefix, StringComparison.Ordinal))
            return false;
        for (var i = DirectoryPrefix.Length; i < name.Length; i++)
        {
            var c = name[i];
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        }
        return true;
    }

    private static void Publish(string root)
    {
        var record = RecordPath;
        if (Reservation is null && !string.IsNullOrEmpty(record))
        {
            using var stream = new FileStream(record, FileMode.Create, FileAccess.Write, FileShare.Read);
            var bytes = Encoding.UTF8.GetBytes(root);
            stream.Write(bytes);
            stream.Flush(true);
        }
        Console.Out.WriteLine("canary=" + root);
        Console.Out.Flush();
    }

    private static void WriteCanary(string path)
    {
        using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew));
        writer.Write(Canary);
    }

    public void Dispose()
    {
        DeleteRoot(Root);
        if (string.Equals(ActiveRoot, Root, StringComparison.Ordinal)) ActiveRoot = null;
    }

    private static void DeleteRoot(string root)
    {
        if (Reservation != null || !IsCanaryDirectoryName(Path.GetFileName(root))) return;
        try
        {
            if (Directory.Exists(root)) LandGraphCanaryRemoval.DeleteOwnedDirectory(root);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"canary delete failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
