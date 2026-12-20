using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2208: tests/rc-project-categories.json must categorise every tracked *.csproj. The rc project planner
/// (<see cref="RcProjectSelection.Read"/>) turns each uncategorised project into an <c>unknown-project:</c> fallback
/// reason (and each test project neither batched nor harness-only into <c>unbatched-test-project:</c>), and any reason
/// makes every rc project selection a Full fallback. Running the planner's own graph read over the committed HEAD tree
/// catches the next new project at Merge instead of at an rc cut. The read runs <c>git</c> in the real checkout (it
/// sees HEAD, not uncommitted edits), hence the strict spawn lane.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RcProjectCategoryCatalogTests
{
    private static readonly string[] CatalogReasons =
    {
        "unknown-project:", "stale-project:", "unknown-batch:", "unbatched-test-project:", "invalid-test-disposition",
        "category-inventory-",
    };

    [Test]
    public void Every_tracked_project_is_in_the_category_catalog()
    {
        var graph = ReadHead();
        graph.Projects.Count.ShouldBeGreaterThan(50, "the planner read too few projects at HEAD");
        var catalogFaults = graph.FallbackReasons
            .Where(r => CatalogReasons.Any(prefix => r.StartsWith(prefix, StringComparison.Ordinal)))
            .ToArray();
        catalogFaults.ShouldBeEmpty(
            "fallback reasons from " + RcProjectSelection.CategoryPath + " (categorise each project; a test project "
            + "also goes in batches or nonQualificationTests): " + string.Join(", ", catalogFaults));
    }

    private static RcProjectGraph ReadHead()
    {
        var head = TestSelectionGit.Run(RepoRoot, new[] { "rev-parse", "HEAD" }).Stdout.Trim();
        head.Length.ShouldBe(40, "rev-parse HEAD");
        return RcProjectSelection.Read(RepoRoot, head);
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
