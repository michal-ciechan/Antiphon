using Antiphon.GitInProcess;

namespace Antiphon.Server.Application.Services;

/// <summary>Memoizes Git's explicit absence verdict for read-only discovery.</summary>
internal sealed class GitRepositoryProbeCache(TimeProvider time)
{
    // Workspace and Files views, ignore preview, area lookup, Check and bind evidence, project
    // and orchestrator readiness, worktree census, and workflow poll readiness use cached discovery.
    // Report and bundle custody, card-file leases and inspection, ignore edits, worktree creation
    // and recovery, and guarded removal require fresh Git reads.
    internal const int MaxEntries = 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    internal const string AbsentMessage = "fatal: not a git repository (or any of the parent directories): .git";

    private readonly Dictionary<string, Generation> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    internal Func<string, string?>? WindowsIdentityResolver { get; set; } =
        OperatingSystem.IsWindows() ? InProcessGitReads.GitRealPath : null;

    internal sealed class Generation
    {
        internal Stamp? Absent;
    }

    internal readonly record struct Stamp(string Key, DateTime DirectoryWriteTime, long Timestamp, Generation Generation);

    internal static bool IsAbsent(int code, string stderr)
    {
        if (code != 128) return false;
        var diagnostic = stderr.AsSpan().Trim();
        if (diagnostic.SequenceEqual(AbsentMessage)) return true;
        if (!diagnostic.StartsWith("fatal: not a git repository (or any parent up to mount point ", StringComparison.Ordinal))
            return false;
        const string boundary = "Stopping at filesystem boundary (GIT_DISCOVERY_ACROSS_FILESYSTEM not set).";
        var lineBreak = diagnostic.LastIndexOf('\n');
        return lineBreak > 0 && diagnostic[..lineBreak].TrimEnd().EndsWith(")", StringComparison.Ordinal)
            && diagnostic[(lineBreak + 1)..].SequenceEqual(boundary);
    }

    internal Stamp? Observe(string directory, bool refresh = false)
    {
        // Relative paths depend on the process cwd. Leave invalid or uninspectable paths to Git.
        if (!Path.IsPathFullyQualified(directory)) return null;
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var key = directory;
            if (WindowsIdentityResolver is { } resolveIdentity)
            {
                // Windows can use case-sensitive and case-insensitive directories on the same volume.
                // Use the filesystem's actual spelling for case aliases without folding distinct names
                // or coalescing different lexical paths through junctions.
                var actual = resolveIdentity(path)?.Replace('/', Path.DirectorySeparatorChar);
                if (actual is null || !string.Equals(path, actual, StringComparison.OrdinalIgnoreCase)) return null;
                key = actual;
            }
            var written = Directory.GetLastWriteTimeUtc(path);
            var timestamp = time.GetTimestamp();
            lock (_gate)
            {
                if (refresh || !_entries.TryGetValue(key, out var generation))
                {
                    if (_entries.Count == MaxEntries && !_entries.ContainsKey(key))
                        _entries.Remove(_entries.Keys.First());
                    _entries[key] = generation = new Generation();
                }
                return new(key, written, timestamp, generation);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal bool IsKnownAbsent(Stamp? observed)
    {
        if (observed is not { } current) return false;
        lock (_gate)
        {
            return _entries.TryGetValue(current.Key, out var generation)
                && ReferenceEquals(generation, current.Generation)
                && generation.Absent is { } previous
                && previous.DirectoryWriteTime == current.DirectoryWriteTime
                && time.GetElapsedTime(previous.Timestamp, current.Timestamp) < Lifetime;
        }
    }

    internal void Record(Stamp? observed)
    {
        if (observed is not { } current) return;
        lock (_gate)
        {
            // Refresh and eviction both retire a generation. An older Git completion cannot revive it.
            if (!_entries.TryGetValue(current.Key, out var generation)
                || !ReferenceEquals(generation, current.Generation)
                || (generation.Absent is { } previous && previous.Timestamp > current.Timestamp))
                return;
            generation.Absent = current;
        }
    }

    // libgit2's direct open does not discover enclosing repositories. Git still handles that
    // discovery and any layouts or configuration that the in-process reader declines.
    internal static bool MayOpenDirectly(string directory)
    {
        if (directory.Length == 0) return false;
        var marker = Path.Combine(directory, ".git");
        return Directory.Exists(marker) || File.Exists(marker) || File.Exists(Path.Combine(directory, "HEAD"));
    }
}
