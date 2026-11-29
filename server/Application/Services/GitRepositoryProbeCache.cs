using Antiphon.GitInProcess;

namespace Antiphon.Server.Application.Services;

/// <summary>Memoizes Git's explicit absence verdict for read-only discovery.</summary>
internal sealed class GitRepositoryProbeCache(TimeProvider time)
{
    // Production files allowed to reference the cache and the entry points that use it.
    internal static IReadOnlyList<string> DiscoverySources { get; } =
    [
        "Application/Interfaces/IWorktreeManager.cs",
        "Application/Services/AgentFilesService.cs",
        "Application/Services/AgentTaskService.cs",
        "Application/Services/DelegateBindRefusalRecovery.cs",
        "Application/Services/DelegateCheckProbe.cs",
        "Application/Services/GitRepositoryProbeCache.cs",
        "Application/Services/GitWorkspaceService.Discovery.cs",
        "Application/Services/OrchestratorWorkspaceLayout.cs",
        "Application/Services/ProjectSetupService.cs",
        "Application/Services/WorkspaceInfoService.cs",
        "Application/Services/WorktreeHealthService.cs",
        "Infrastructure/ExternalChanges/ChangeDetectionService.cs",
        "Infrastructure/Git/WorktreeManager.Discovery.cs",
    ];
    internal const int MaxEntries = 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    internal const string AbsentMessage = "fatal: not a git repository (or any of the parent directories): .git";

    private static readonly TimeSpan WindowsObservationBudget = TimeSpan.FromSeconds(1);
    // Win32 can hold a worker after its caller's deadline. Keep that outstanding work bounded
    // across all discovery callers and bypass the cache when all workers are occupied.
    private static readonly SemaphoreSlim WindowsObservers = new(4, 4);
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

    internal async ValueTask<Stamp?> ObserveAsync(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (LexicalPath(directory) is not { } path) return null;
        var identity = WindowsIdentityResolver is { } resolver
            ? await ObserveWindowsAsync(path, resolver, ct)
            : ReadIdentity(path, null);
        ct.ThrowIfCancellationRequested();
        if (identity is not { } observed) return null;

        var timestamp = time.GetTimestamp();
        lock (_gate)
        {
            if (!_entries.TryGetValue(observed.Key, out var generation))
            {
                if (_entries.Count == MaxEntries) _entries.Remove(_entries.Keys.First());
                _entries[observed.Key] = generation = new Generation();
            }
            return new(observed.Key, observed.WriteTime, timestamp, generation);
        }
    }

    internal void Invalidate(string directory)
    {
        if (LexicalPath(directory) is not { } path) return;
        lock (_gate)
        {
            if (WindowsIdentityResolver is null)
            {
                _entries.Remove(path);
                return;
            }

            // Every stored Windows key differs from its input path by case at most.
            // Retire all spelling matches without resolving the path or merging their misses.
            foreach (var key in _entries.Keys.Where(key => key.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray())
                _entries.Remove(key);
        }
    }

    private static string? LexicalPath(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private static async Task<(string Key, DateTime WriteTime)?> ObserveWindowsAsync(
        string path, Func<string, string?> resolver, CancellationToken ct)
    {
        if (!WindowsObservers.Wait(0)) return null;
        var pending = Task.Run(() =>
        {
            try { return ct.IsCancellationRequested ? null : ReadIdentity(path, resolver); }
            finally { WindowsObservers.Release(); }
        });
        try { return await pending.WaitAsync(WindowsObservationBudget, ct); }
        catch (TimeoutException) { return null; }
    }

    private static (string Key, DateTime WriteTime)? ReadIdentity(string path, Func<string, string?>? resolver)
    {
        try
        {
            var key = path;
            if (resolver is not null)
            {
                // Keep distinct names in case-sensitive directories distinct. Reject junction aliases.
                var actual = resolver(path)?.Replace('/', Path.DirectorySeparatorChar);
                if (actual is null || !path.Equals(actual, StringComparison.OrdinalIgnoreCase)) return null;
                key = actual;
            }
            return (key, Directory.GetLastWriteTimeUtc(path));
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
