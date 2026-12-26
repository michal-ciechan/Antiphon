using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.IO.ReadThrough;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// When this run selects a repository invariant, reads the checkout's sources into
/// <see cref="ReadThroughFileSystem.Shared"/> in the background, 16 at a time, so the invariants and the Antiphon.Nightly
/// scans they drive find them in memory instead of each waiting out Defender's first-open scans (about 23 s for the
/// checkout's 8,700 <c>*.cs</c> files cold). Tests start at once: one that asks for a file before the warm-up reaches it
/// reads it itself, and one that asks while it is being read shares that read. A run that selects no repository
/// invariant reads nothing.
/// </summary>
internal static class CheckoutWarmup
{
    internal const string Category = "RepositoryInvariant";

    /// <summary>What the invariants read most. Other files are read, and kept, on first use.</summary>
    internal static readonly string[] Pathspecs = ["*.cs", "*.csproj", "*.props", "*.targets"];

    [Before(Assembly)]
    public static void Start(AssemblyHookContext context)
    {
        var tests = context.AllTests.Select(test => (test.Metadata.TestDetails.ClassType.Namespace, (IReadOnlyList<string>)test.Metadata.TestDetails.Categories));
        if (!Selects(tests, context.TestSessionContext.TestFilter)) return;
        var root = FindCheckout(AppContext.BaseDirectory);
        if (root is null) return;
        new Thread(() =>
        {
            try
            {
                ReadThroughFileSystem.Shared.Warm(TrackedFiles(root));
            }
            catch (Exception)
            {
                // A warm-up that cannot list the checkout leaves every read to its test, as before.
            }
        }) { IsBackground = true, Name = "Checkout warm-up" }.Start();
    }

    /// <summary>
    /// True when a selected test is a repository invariant. TUnit narrows the assembly's test list by names only, so
    /// under a whole-assembly namespace or category filter (<c>/*/*.Invariants/*/*</c>, <c>/*/*/*/*[Category=Unit]</c>)
    /// the list still holds every test and is narrowed here, as SharedStoreWarmup narrows it.
    /// </summary>
    internal static bool Selects(IEnumerable<(string? Namespace, IReadOnlyList<string> Categories)> tests, string? filter)
    {
        var suffix = filter is not null && Regex.Match(filter, @"^/\*/\*(?<suffix>\.[A-Za-z0-9_]+)/\*/\*$") is { Success: true } byNamespace
            ? byNamespace.Groups["suffix"].Value
            : null;
        var category = filter is not null && Regex.Match(filter, @"^/\*/\*/\*/\*\[Category=(?<name>[A-Za-z0-9_]+)\]$") is { Success: true } byCategory
            ? byCategory.Groups["name"].Value
            : null;
        return tests.Any(test =>
            (suffix is null || test.Namespace?.EndsWith(suffix, StringComparison.Ordinal) == true)
            && (category is null || test.Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
            && test.Categories.Contains(Category, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The checkout holding <paramref name="start"/> (a <c>.git</c> folder, or a worktree's <c>.git</c> file).</summary>
    internal static string? FindCheckout(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            var git = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return directory.FullName;
        }
        return null;
    }

    // The tracked files that match Pathspecs, as full paths. The listing is the process-wide one (TrackedCheckout);
    // git reads no file content here, and Defender does not scan git.exe on the maintainers' laptops.
    private static IEnumerable<string> TrackedFiles(string root) =>
        TrackedCheckout.Files(root, timeoutSeconds: 30)
            .Where(relative => Pathspecs.Any(spec => relative.EndsWith(spec[1..], StringComparison.Ordinal)))
            .Select(relative => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
}

// Keep the listing with the warm-up source shared by both invariant assemblies.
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
