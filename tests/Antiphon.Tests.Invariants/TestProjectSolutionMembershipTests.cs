using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2207: a committed test project that Antiphon.sln does not list is never built by the rc Full build and shows as
/// <c>not-built</c> in the land-graph audit. Every project in the policy's test-project census
/// (<see cref="NightlyPolicy.TestProjectPaths"/>) is a solution member or carries a reason in
/// tests/solution-test-project-exclusions.json, so the next orphan fails at Merge instead of at an rc cut.
/// The same census must agree with the execution policy before qualification can start.
/// The census runs <c>git ls-files</c> in the real checkout, hence the strict spawn lane.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class TestProjectSolutionMembershipTests
{
    private const string ExclusionsPath = "tests/solution-test-project-exclusions.json";

    private static readonly Regex SolutionProject = new(
        "^Project\\(\"\\{[^}]+\\}\"\\)\\s*=\\s*\"[^\"]*\",\\s*\"([^\"]+\\.csproj)\"",
        RegexOptions.CultureInvariant);

    [Test]
    public void Every_test_project_matches_the_execution_policy()
    {
        var policy = NightlyPolicy.Read(RepoRoot, NightlyPolicy.PolicyPath(RepoRoot));
        var census = NightlyPolicy.TestProjectUniverse(RepoRoot, policy.Object);
        census.Disk.ShouldNotBeEmpty("the test-project census found no project");
        census.Ok.ShouldBeTrue(census.Message);
    }

    [Test]
    public void Every_test_project_is_in_the_solution_or_excluded()
    {
        var census = NightlyPolicy.TestProjectPaths(RepoRoot);
        census.ShouldNotBeEmpty("the test-project census found no project");
        var solution = SolutionProjects();
        var excluded = Exclusions();
        var orphans = census.Where(p => !solution.Contains(p) && !excluded.ContainsKey(p)).ToArray();
        orphans.ShouldBeEmpty(
            "test projects neither in Antiphon.sln nor in " + ExclusionsPath + " (add each to the solution, "
            + "or record why it stays out): " + string.Join(", ", orphans));
    }

    [Test]
    public void Every_exclusion_is_a_test_project_outside_the_solution_with_a_reason()
    {
        var census = NightlyPolicy.TestProjectPaths(RepoRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var solution = SolutionProjects();
        foreach (var (path, reason) in Exclusions())
        {
            census.ShouldContain(path, "stale exclusion: not a committed test project: " + path);
            solution.ShouldNotContain(path, "stale exclusion: already in Antiphon.sln: " + path);
            reason.ShouldNotBeNullOrWhiteSpace("exclusion without a reason: " + path);
        }
    }

    private static HashSet<string> SolutionProjects()
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(Path.Combine(RepoRoot, "Antiphon.sln")))
        {
            var match = SolutionProject.Match(line);
            if (match.Success) projects.Add(match.Groups[1].Value.Replace('\\', '/'));
        }
        projects.ShouldNotBeEmpty("Antiphon.sln lists no project");
        return projects;
    }

    private static Dictionary<string, string> Exclusions()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, ExclusionsPath)));
        document.RootElement.GetProperty("schemaVersion").GetInt32().ShouldBe(1);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in document.RootElement.GetProperty("excluded").EnumerateObject())
            result.Add(entry.Name, entry.Value.GetString() ?? "");
        return result;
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
