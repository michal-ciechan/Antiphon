using System.Diagnostics;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// The rc29 pre-cut gate (master dca839a4c): client/src/features/review/checks gained gateReasons.ts next to
/// GateReasons.tsx. On a case-insensitive file system the extensionless import <c>./checks/GateReasons</c> resolved to
/// the .ts file first, so the Windows client build broke while Linux built. Two rules keep a Windows checkout
/// equivalent to a Linux one:
/// <list type="bullet">
/// <item>no two tracked paths (files or the directories that hold them) differ only by case, which a case-insensitive
/// checkout cannot hold at all;</item>
/// <item>no two tracked script modules in one directory have extensionless specifiers that differ only by case, which
/// a case-insensitive module resolver cannot tell apart.</item>
/// </list>
/// The census runs <c>git ls-files</c> in the real checkout, hence the strict spawn lane.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class TrackedPathCaseCollisionInvariantTests
{
    private static readonly HashSet<string> ModuleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs",
    };

    [Test]
    public void Collision_rules_flag_case_only_differences_and_nothing_else()
    {
        Collisions(["client/src/a/GateReasons.tsx", "client/src/a/GateReasons.test.tsx", "client/src/a/gateReasonsOf.ts",
                "client/src/b/gateReasons.ts", "docs/Readme.md", "docs/other.md"])
            .ShouldBeEmpty("healthy tree: distinct stems, or equal stems in different directories");

        Collisions(["server/Foo.cs", "server/foo.cs"])
            .ShouldContain(p => p.StartsWith("case-path:", StringComparison.Ordinal) && p.Contains("server/Foo.cs")
                && p.Contains("server/foo.cs"), "file paths differing only by case");

        Collisions(["docs/Guide/a.md", "docs/guide/b.md"])
            .ShouldContain(p => p.StartsWith("case-path:", StringComparison.Ordinal) && p.Contains("docs/Guide")
                && p.Contains("docs/guide"), "directories differing only by case");

        Collisions(["client/src/checks/GateReasons.tsx", "client/src/checks/gateReasons.ts"])
            .ShouldContain(p => p.StartsWith("case-module:", StringComparison.Ordinal)
                && p.Contains("client/src/checks/GateReasons.tsx") && p.Contains("client/src/checks/gateReasons.ts"),
                "the dca839a4c shape: module specifiers differing only by case");

        Collisions(["client/src/x/Util.js", "client/src/x/util.mts"])
            .ShouldContain(p => p.StartsWith("case-module:", StringComparison.Ordinal), "any module extension pair");

        Collisions(["client/src/x/Util.md", "client/src/x/util.ts"])
            .ShouldBeEmpty("a non-module file does not take part in module resolution");
    }

    [Test]
    public async Task No_tracked_paths_or_module_specifiers_differ_only_by_case()
    {
        var root = RepoRoot;
        var paths = (await Git(root, "ls-files", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        paths.Length.ShouldBeGreaterThan(1000, "the tracked-path census found too few files");
        paths.ShouldContain("client/src/features/review/checks/GateReasons.tsx", "census sanity: a known client module");

        var problems = Collisions(paths);
        problems.ShouldBeEmpty(
            "tracked paths that a case-insensitive (Windows) checkout or module resolver cannot tell apart; rename one "
            + "side with git mv to a name that differs by more than case:\n" + string.Join("\n", problems));
    }

    internal static List<string> Collisions(IReadOnlyCollection<string> paths)
    {
        var problems = new List<string>();

        var spellings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            spellings.Add(path);
            for (var slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
                spellings.Add(path[..slash]);
        }
        foreach (var group in spellings.GroupBy(s => s, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add("case-path: " + string.Join(" | ", group.Order(StringComparer.Ordinal)));

        var modules = paths.Where(p => ModuleExtensions.Contains(Path.GetExtension(p)));
        foreach (var group in modules.GroupBy(Specifier, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Select(Specifier).Distinct(StringComparer.Ordinal).Count() > 1)
                problems.Add("case-module: " + string.Join(" | ", group.Order(StringComparer.Ordinal)));
        }
        return problems;
    }

    private static string Specifier(string path) => path[..^Path.GetExtension(path).Length];

    private static async Task<string> Git(string root, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
        }
        process.ExitCode.ShouldBe(0, "git " + string.Join(" ", arguments) + "\n" + await stderr);
        return await stdout;
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln) from test base dir.");
        }
    }
}
