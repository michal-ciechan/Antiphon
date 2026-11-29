namespace Antiphon.Server.Application.Services;

/// <summary>Memoizes Git's explicit absence verdict for read-only discovery.</summary>
internal sealed class GitRepositoryProbeCache(TimeProvider time)
{
    internal const int MaxEntries = 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    internal const string AbsentMessage = "fatal: not a git repository (or any of the parent directories): .git";

    // Ordinal avoids aliasing distinct paths in case-sensitive directories, including on Windows.
    private readonly Dictionary<string, Stamp> _absent = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    internal readonly record struct Stamp(DateTime DirectoryWriteTime, long Timestamp);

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

    internal Stamp? Observe(string directory)
    {
        // Relative paths depend on the process cwd. Leave invalid or uninspectable paths to Git.
        if (!Path.IsPathFullyQualified(directory)) return null;
        try
        {
            return new(Directory.GetLastWriteTimeUtc(directory), time.GetTimestamp());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal bool IsKnownAbsent(string directory, Stamp? observed)
    {
        if (observed is not { } current) return false;
        lock (_gate)
        {
            return _absent.TryGetValue(directory, out var previous)
                && previous.DirectoryWriteTime == current.DirectoryWriteTime
                && time.GetElapsedTime(previous.Timestamp, current.Timestamp) < Lifetime;
        }
    }

    internal void Record(string directory, Stamp? observed)
    {
        if (observed is not { } current) return;
        lock (_gate)
        {
            if (_absent.TryGetValue(directory, out var previous) && previous.Timestamp > current.Timestamp)
                return;
            if (_absent.Count == MaxEntries && !_absent.ContainsKey(directory))
                _absent.Remove(_absent.Keys.First());
            _absent[directory] = current;
        }
    }

    internal void Forget(string directory)
    {
        lock (_gate)
            _absent.Remove(directory);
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
