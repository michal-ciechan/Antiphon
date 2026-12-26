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
        var (exit, stdout, stderr, timedOut) = Run(Path.GetFullPath(root), ReadSeconds,
            ["-c", "core.fsmonitor=false", "grep", "-F", "-I", "-l", "-z", "--", fixedText, "--", pathspec]);
        if (timedOut)
            throw new TimeoutException($"git grep exceeded {ReadSeconds} seconds." + Detail(stderr));
        // Exit 1 is "no match".
        if (exit == 1 && string.IsNullOrWhiteSpace(stderr))
            return [];
        if (exit != 0)
            throw new InvalidOperationException("git grep failed: " + stderr.Trim());
        return stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string[] ReadListing(string root, int timeoutSeconds)
    {
        var (exit, stdout, stderr, timedOut) = Run(root, timeoutSeconds, ["-c", "core.fsmonitor=false", "ls-files", "-z"]);
        if (timedOut)
            throw new TimeoutException($"git ls-files exceeded {timeoutSeconds} seconds." + Detail(stderr));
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
    private static (int Exit, string Stdout, string Stderr, bool TimedOut) Run(string root, int timeoutSeconds, string[] arguments)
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
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git.");
        var stdout = "";
        var stderr = "";
        var output = new Thread(() => stdout = process.StandardOutput.ReadToEnd()) { IsBackground = true, Name = "tracked-checkout stdout" };
        var error = new Thread(() => stderr = process.StandardError.ReadToEnd()) { IsBackground = true, Name = "tracked-checkout stderr" };
        output.Start();
        error.Start();
        if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            try { process.WaitForExit(5_000); }
            catch (InvalidOperationException) { }
            output.Join(5_000);
            error.Join(5_000);
            return (128, "", stderr, true);
        }

        output.Join();
        error.Join();
        return (process.ExitCode, stdout, stderr, false);
    }
}
