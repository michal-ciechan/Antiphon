namespace Antiphon.Checkpoints;

/// <summary>
/// One worktree has one output per project, so a build must not start while another process's test host runs from it.
/// A run, and a row that builds, hold this lock alone from before the build until the last test host has ended; a
/// <c>--no-build</c> row shares it. The lock is a file in the worktree's own git directory, held open, so the system
/// releases it when its process ends. A second caller waits and says so; it never builds over a loaded output. A folder
/// without a git directory has no lock, and an ordinary <c>dotnet build</c> does not take it: one build at a time per
/// worktree stays the rule for those.
/// <para>
/// A row that the holder's own children start (a command row, or a test that runs a row) would wait for its parent for
/// ever. Every holder therefore has a random token and holds a second file named after it, and hands <c>lock file|token</c>
/// to its children (<see cref="Variable"/>). A row given that value skips the wait only for the same lock file and only
/// while the token's file is held, which says that the holder lives; rows under one holder take turns on a lock of that
/// token. Any other value, a wrong or old token, and a holder that has ended take the worktree's lock like everyone else.
/// The token is a file of its own because a file that .NET holds alone cannot be read by another process on Linux.
/// </para>
/// </summary>
internal sealed class WorktreeOutputLock : IDisposable
{
    public const string Variable = "ANTIPHON_CHECKPOINT_OUTPUT_LOCK";
    public const string FileName = "antiphon-build-output.lock";
    private const string Prefix = "antiphon-build-output.";
    private const string HolderSuffix = ".holder";
    private const string NestedSuffix = ".nested.lock";
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private readonly FileStream? _held;
    private readonly FileStream? _holder;
    private readonly string? _nested;

    private WorktreeOutputLock(string? path, FileStream? held)
    {
        FilePath = path;
        _held = held;
        if (path is null || held is null)
            return;
        var token = Guid.NewGuid().ToString("N");
        try
        {
            _holder = new FileStream(Sibling(path, token, HolderSuffix), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.DeleteOnClose);
            _nested = Sibling(path, token, NestedSuffix);
            Handover = path + "|" + token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without its token file this holder hands over nothing, and a row below it waits like any other.
        }
    }

    /// <summary>The worktree's lock file, or null when this worktree has none.</summary>
    public string? FilePath { get; }

    /// <summary>What a child of this holder gets as <see cref="Variable"/>; null when there is no hold to run under.</summary>
    public string? Handover { get; }

    /// <summary>The held lock, or null when another process still held it after <paramref name="wait"/>.</summary>
    public static async Task<WorktreeOutputLock?> AcquireAsync(string worktree, bool exclusive, TimeSpan wait,
        Func<string, string?> environment, Action<string> log, CancellationToken cancellationToken)
    {
        if (GitDirectory(worktree) is not { } directory)
            return new WorktreeOutputLock(null, null);
        var path = Path.Combine(directory, FileName);
        var handed = environment(Variable);
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        var said = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Asked again on every try: the holder above may end while this row waits for its turn.
            var file = LiveToken(handed, path) is { } token ? Sibling(path, token, NestedSuffix) : path;
            try
            {
                var held = exclusive
                    ? new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(file, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
                if (exclusive && file == path)
                    DeleteLeftovers(directory);
                return new WorktreeOutputLock(path, held);
            }
            catch (UnauthorizedAccessException)
            {
                // A read-only git directory cannot hold a lock; the row runs as it did before the lock existed.
                return new WorktreeOutputLock(null, null);
            }
            catch (IOException) when (Directory.Exists(directory))
            {
                // Said before the limit is looked at: one slow try can use up a short wait by itself.
                var minute = (int)waiting.Elapsed.TotalMinutes;
                if (minute != said)
                {
                    said = minute;
                    log("BUILD OUTPUT waiting: another checkpoint run or row uses this worktree's output (" + file + ")");
                }
                if (waiting.Elapsed >= wait)
                {
                    log("BUILD OUTPUT timeout: another checkpoint run or row still uses this worktree's output (" + file + ")");
                    return null;
                }
            }
            await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    // The token of the holder this process runs under, when it holds this very lock file and is alive.
    private static string? LiveToken(string? handed, string path)
    {
        var split = handed?.LastIndexOf('|') ?? -1;
        if (split < 0)
            return null;
        var token = handed![(split + 1)..];
        return Guid.TryParseExact(token, "N", out _)
            && string.Equals(handed[..split], path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && IsHeld(Sibling(path, token, HolderSuffix)) ? token : null;
    }

    // Readers do not disturb each other, so two rows may ask at once; only a holder refuses this open.
    private static bool IsHeld(string file)
    {
        try
        {
            using var probe = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    // A killed holder cannot delete its files. The next one that holds the worktree alone does.
    private static void DeleteLeftovers(string directory)
    {
        foreach (var suffix in new[] { HolderSuffix, NestedSuffix })
            foreach (var file in Directory.EnumerateFiles(directory, Prefix + "*" + suffix))
                if (!IsHeld(file))
                    TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Sibling(string path, string token, string suffix) =>
        Path.Combine(Path.GetDirectoryName(path)!, Prefix + token + suffix);

    // The worktree's own git directory: .git itself, or the folder a linked worktree's .git file names.
    internal static string? GitDirectory(string worktree)
    {
        var git = Path.Combine(worktree, ".git");
        if (Directory.Exists(git))
            return Path.GetFullPath(git);
        try
        {
            if (!File.Exists(git))
                return null;
            var line = File.ReadLines(git).FirstOrDefault() ?? "";
            if (!line.StartsWith("gitdir:", StringComparison.Ordinal))
                return null;
            var directory = Path.GetFullPath(Path.Combine(worktree, line["gitdir:".Length..].Trim()));
            return Directory.Exists(directory) ? directory : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        // The token first: no row starts under a hold that is ending.
        _holder?.Dispose();
        if (_nested is not null)
            TryDelete(_nested);
        _held?.Dispose();
    }
}
