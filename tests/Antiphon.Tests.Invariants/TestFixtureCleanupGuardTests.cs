using System.Xml.Linq;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Git fixture trees are removed with ReadOnlyDirectory.Delete. The compiler checks it in every test project
/// (TestFixtureCleanupAnalyzer, ANT1016/ANT1017, src/Antiphon.Analyzers; its unit tests are in tests/Antiphon.Tests/Analyzers),
/// so this class proves that every project under tests/ runs the repository analyzers. The class and method names stay: the
/// merge qualification preflight (scripts/lib/Antiphon.Nightly/QualificationInvariantPreflight.cs) selects this class.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class TestFixtureCleanupGuardTests
{
    [Test]
    public void Git_fixtures_use_read_only_safe_directory_cleanup()
    {
        var tests = Path.Combine(DockerStackDocuments.RepoRoot, "tests");
        var projects = Directory.EnumerateDirectories(tests)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj"))
            .Order(StringComparer.Ordinal).ToArray();
        projects.Length.ShouldBeGreaterThan(80, "the census must see the test projects");

        var unwired = new List<string>();
        foreach (var path in projects)
        {
            var name = "tests/" + Path.GetRelativePath(tests, path).Replace('\\', '/');
            var document = XDocument.Load(path);
            var analyzers = document.Descendants("ProjectReference")
                .Where(reference => ((string?)reference.Attribute("Include"))?.Replace('\\', '/')
                    .EndsWith("/src/Antiphon.Analyzers/Antiphon.Analyzers.csproj", StringComparison.Ordinal) == true)
                .ToArray();
            if (analyzers.Length != 1 || (string?)analyzers[0].Attribute("OutputItemType") != "Analyzer"
                || analyzers[0].AncestorsAndSelf().Any(element => element.Attribute("Condition") is not null))
                unwired.Add(name + ": needs one unconditional ProjectReference to src/Antiphon.Analyzers with OutputItemType=\"Analyzer\"");
            if (document.Descendants().Any(element => element.Name.LocalName is "RunAnalyzers" or "RunAnalyzersDuringBuild"))
                unwired.Add(name + ": sets RunAnalyzers");
        }

        unwired.ShouldBeEmpty("test projects the compiler does not check for raw Git fixture deletes (ANT1016):\n"
            + string.Join("\n", unwired));
    }
}
