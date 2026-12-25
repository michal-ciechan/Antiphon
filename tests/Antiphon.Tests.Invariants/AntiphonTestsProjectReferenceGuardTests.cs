using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Antiphon.Tests builds no other test project. A reference to one, a staged copy of one or a build task over one makes
/// every Antiphon.Tests build pay for that project too, which is what splitting it out removed. A check that reads other test
/// projects' compiled assemblies belongs in Antiphon.Tests.AssemblyCensus. The walk follows the project references, so a
/// support project cannot bring one in either. A test project is one whose name ends in .Tests, or one with a suite of its
/// own (a primary project of tests/test-execution-policy.json); support projects and the probe and fixture hosts are neither.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class AntiphonTestsProjectReferenceGuardTests
{
    private const string Project = "tests/Antiphon.Tests/Antiphon.Tests.csproj";

    /// <summary>Test projects Antiphon.Tests may build, each with its reason. Keep it empty.</summary>
    private static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    [Test]
    public void Antiphon_Tests_builds_no_other_test_project()
    {
        var root = DockerStackDocuments.RepoRoot;
        var policy = NightlyPolicy.Read(root, NightlyPolicy.PolicyPath(root)).Object;
        var suites = policy.Suites.Values.Where(suite => !string.IsNullOrWhiteSpace(suite.Project)).Select(suite => suite.Project.Replace('\\', '/')).ToArray();
        suites.ShouldContain(Project, "the execution policy names the suite projects");
        var edges = Edges(root);
        edges.Count.ShouldBeGreaterThan(20, "the walk read the project's references");

        var offenders = TestProjectEdges(edges, suites).Where(edge => !Allowed.ContainsKey(edge.To)).Select(edge => edge.ToString()).ToArray();
        offenders.ShouldBeEmpty("Antiphon.Tests must not build another test project. Move the check that needs it to "
            + "tests/Antiphon.Tests.AssemblyCensus:\n" + string.Join('\n', offenders));
        Allowed.Values.ShouldAllBe(reason => !string.IsNullOrWhiteSpace(reason));
        Allowed.Keys.Except(TestProjectEdges(edges, suites).Select(edge => edge.To), StringComparer.OrdinalIgnoreCase)
            .ShouldBeEmpty("stale allowance: Antiphon.Tests does not build it");
    }

    [Test]
    [Arguments("""<ProjectReference Include="..\Other.Tests\Other.Tests.csproj" />""", "ProjectReference")]
    [Arguments("""<ProjectReference Include="../Other.Tests/Other.Tests.csproj" ReferenceOutputAssembly="false" Private="false" />""", "ProjectReference")]
    [Arguments("""<StagedHelper Include="$(MSBuildThisFileDirectory)..\Other.Tests\Other.Tests.csproj" Folder="other" Glob="**\*" />""", "StagedHelper")]
    [Arguments("""<ProjectReference Include="../Suite.Named/Suite.Named.csproj" />""", "ProjectReference")]
    [Arguments("""<ProjectReference Include="../Support/Support.csproj;../Other.Tests/Other.Tests.csproj" />""", "ProjectReference")]
    public void A_reference_or_staging_of_a_test_project_is_reported(string item, string kind)
    {
        var edge = Scan(item, "").ShouldHaveSingleItem();
        edge.From.ShouldBe(Project);
        edge.Kind.ShouldBe(kind);
        edge.To.ShouldBeOneOf("tests/Other.Tests/Other.Tests.csproj", "tests/Suite.Named/Suite.Named.csproj");
    }

    [Test]
    public void A_test_project_behind_a_support_project_or_a_build_task_is_reported()
    {
        Scan("""<ProjectReference Include="../Support/Support.csproj" />""", """<ProjectReference Include="../Other.Tests/Other.Tests.csproj" />""")
            .ShouldHaveSingleItem().From.ShouldBe("tests/Support/Support.csproj");
        Scan("", "", """<Target Name="Stage"><MSBuild Projects="$(MSBuildThisFileDirectory)..\Other.Tests\Other.Tests.csproj" /></Target>""")
            .ShouldHaveSingleItem().Kind.ShouldBe("MSBuild");
        Scan("""<ProjectReference Include="../Support/Support.csproj" /><StagedHelper Include="$(MSBuildThisFileDirectory)../Probe/Probe.csproj" Folder="probe" />""", "")
            .ShouldBeEmpty("support projects and probe hosts are allowed");
    }

    private static IReadOnlyList<Edge> Scan(string item, string supportItem, string target = "")
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            Write(root, Project, $"<Project><ItemGroup>{item}</ItemGroup>{target}</Project>");
            Write(root, "tests/Support/Support.csproj", $"<Project><ItemGroup>{supportItem}</ItemGroup></Project>");
            foreach (var other in new[] { "Other.Tests", "Suite.Named", "Probe" })
                Write(root, $"tests/{other}/{other}.csproj", "<Project />");
            return TestProjectEdges(Edges(root), [Project, "tests/Suite.Named/Suite.Named.csproj"]);
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    private sealed record Edge(string From, string Kind, string To)
    {
        public override string ToString() => $"{From} {Kind} {To}";
    }

    private static IReadOnlyList<Edge> TestProjectEdges(IEnumerable<Edge> edges, string[] suites) =>
        [.. edges.Where(edge => !edge.To.Equals(Project, StringComparison.OrdinalIgnoreCase)
            && (Path.GetFileNameWithoutExtension(edge.To).EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                || suites.Contains(edge.To, StringComparer.OrdinalIgnoreCase)))];

    /// <summary>Every project Antiphon.Tests builds: references, staged helpers and MSBuild tasks, through the referenced projects.</summary>
    private static IReadOnlyList<Edge> Edges(string root)
    {
        var edges = new List<Edge>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>([Project]);
        while (pending.TryDequeue(out var from))
        {
            if (!seen.Add(from))
                continue;
            var directory = Path.GetDirectoryName(Path.Combine(root, from))!;
            foreach (var element in XDocument.Load(Path.Combine(root, from)).Descendants())
            {
                var kind = element.Name.LocalName;
                var value = kind switch
                {
                    "ProjectReference" or "StagedHelper" => (string?)element.Attribute("Include"),
                    "MSBuild" => (string?)element.Attribute("Projects"),
                    _ => null,
                };
                foreach (var part in (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    // Projects="@(StagedHelper)" names the items above.
                    if (part.StartsWith("@(", StringComparison.Ordinal))
                        continue;
                    var relative = part.Replace("$(MSBuildThisFileDirectory)", "", StringComparison.Ordinal).Replace('\\', '/');
                    var path = Path.GetFullPath(Path.Combine(directory, relative));
                    File.Exists(path).ShouldBeTrue($"{from} {kind} {part}: the project it names was not found");
                    var to = Path.GetRelativePath(root, path).Replace('\\', '/');
                    edges.Add(new Edge(from, kind, to));
                    pending.Enqueue(to);
                }
            }
        }
        return edges;
    }

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
