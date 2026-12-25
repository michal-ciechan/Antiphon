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

    // The tracked files that match Pathspecs, as full paths. git reads no file content here, and Defender does not scan
    // git.exe on the maintainers' laptops, so the listing itself costs no first-open scans.
    private static IEnumerable<string> TrackedFiles(string root)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-c", "core.fsmonitor=false", "ls-files", "-z", "--" }.Concat(Pathspecs))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start git ls-files.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5_000);
            throw new TimeoutException("git ls-files exceeded 30 seconds.");
        }
        var paths = output.GetAwaiter().GetResult();
        _ = error.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException("git ls-files failed.");
        return paths.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(relative => Path.Combine(root, relative));
    }
}
