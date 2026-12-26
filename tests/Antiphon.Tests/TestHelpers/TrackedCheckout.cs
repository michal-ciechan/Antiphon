using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Repository invariants share the first successful <c>git ls-files</c> per checkout and process.
/// </summary>
internal static class TrackedCheckout
{
    private const int ReadSeconds = 15;
    private static readonly ConcurrentDictionary<string, Listing> Listings = new(StringComparer.Ordinal);

    internal sealed class Listing
    {
        private readonly Lock _gate = new();
        private string[]? _files;

        internal string[] Get(Func<string[]> read)
        {
            // A caller waiting on a failed warm-up must get its own attempt.
            lock (_gate)
                return _files ??= read();
        }
    }

    /// <summary>Tracked paths relative to <paramref name="root"/>, '/' separated, as <c>git ls-files -z</c> prints them.</summary>
    internal static string[] Files(string root, int timeoutSeconds = ReadSeconds)
    {
        var key = Path.GetFullPath(root);
        return Listings.GetOrAdd(key, static _ => new Listing()).Get(() => ReadListing(key, timeoutSeconds));
    }

    /// <summary>Tracked files under <paramref name="pathspec"/> whose text contains <paramref name="fixedText"/> (git grep -F -l).</summary>
    internal static string[] GrepFiles(string root, string fixedText, string pathspec)
    {
        var (exit, stdout, stderr) = Run(Path.GetFullPath(root), ReadSeconds,
            ["grep", "-F", "-I", "-l", "-z", "--", fixedText, "--", pathspec]);
        // Exit 1 is "no match".
        if (exit == 1 && string.IsNullOrWhiteSpace(stderr))
            return [];
        if (exit != 0)
            throw new InvalidOperationException("git grep failed: " + stderr.Trim());
        return stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string[] ReadListing(string root, int timeoutSeconds)
    {
        var (exit, stdout, stderr) = Run(root, timeoutSeconds, ["ls-files", "-z"]);
        if (exit != 0)
            throw new InvalidOperationException("git ls-files failed: " + stderr.Trim());
        return stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string Detail(string stderr)
    {
        var text = stderr.Trim();
        return text.Length == 0 ? "" : " " + text;
    }

    // Pipes drain on their own threads. A full test-host pool must not be what stops the read:
    // ReadToEndAsync waits for a pool thread, the pipe fills, and git sits until the limit.
    private static (int Exit, string Stdout, string Stderr) Run(string root, int timeoutSeconds, string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
        };
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.fsmonitor=false");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var stdout = Task.Factory.StartNew(process.StandardOutput.ReadToEnd,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var stderr = Task.Factory.StartNew(process.StandardError.ReadToEnd,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            try { process.WaitForExit(5_000); }
            catch (InvalidOperationException) { }
            try { Task.WaitAll([stdout, stderr], 5_000); }
            catch (AggregateException) { } // Preserve the original timeout if killing git broke a pipe.
            var detail = stderr.IsCompletedSuccessfully ? Detail(stderr.Result) : "";
            throw new TimeoutException($"git {arguments[0]} exceeded {timeoutSeconds} seconds." + detail);
        }

        if (!Task.WaitAll([stdout, stderr], 30_000))
            throw new TimeoutException($"git {arguments[0]} exited but its output did not drain within 30 seconds.");
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
