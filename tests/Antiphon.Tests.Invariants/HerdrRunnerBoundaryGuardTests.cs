using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Herdr boundary in the session runner (owner decision 2026-12-01, Herdr extraction slices 7, 8 and 16;
/// docs/herdr-sessions.md "Herdr boundary in the session runner" and "Herdr project in the session runner"). Since
/// slice 8 the runner's Herdr backend is its own assembly, <c>src/Antiphon.SessionRunner.Herdr</c>, which references
/// <c>src/Antiphon.SessionRunner.Abstractions</c> and never the runner; the runner references both. The compiler checks
/// the code side (RunnerBoundaryAnalyzer, ANT1025-ANT1027, unit-tested in tests/Antiphon.Tests/Analyzers): runner code
/// names a Herdr type only through the ports or an allow-list row, and holds no Herdr*.cs file. This class checks the
/// project files.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HerdrRunnerBoundaryGuardTests
{
    private const string HerdrProject = "src/Antiphon.SessionRunner.Herdr/Antiphon.SessionRunner.Herdr.csproj";
    private const string AbstractionsProject = "src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj";
    private const string RunnerProject = "src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj";

    [Test]
    public void Herdr_project_and_abstractions_never_reference_the_runner()
    {
        var root = RepoRoot();
        ProjectReferences(root, AbstractionsProject).ShouldNotContain(name =>
            name.StartsWith("Antiphon.SessionRunner", StringComparison.Ordinal) && name != "Antiphon.SessionRunner.Contracts",
            "the abstractions sit below both the runner and its Herdr backend");
        var herdr = ProjectReferences(root, HerdrProject);
        herdr.ShouldNotContain("Antiphon.SessionRunner", "the Herdr backend reaches the runner through IHerdrRunnerHost");
        herdr.ShouldContain("Antiphon.SessionRunner.Abstractions");
        var runner = ProjectReferences(root, RunnerProject);
        runner.ShouldContain("Antiphon.SessionRunner.Herdr");
        runner.ShouldContain("Antiphon.SessionRunner.Abstractions");
    }

    /// <summary>The project names (file names without extension) <paramref name="project"/> references.</summary>
    private static List<string> ProjectReferences(string root, string project) =>
        XDocument.Load(Path.Combine(root, project)).Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value.Replace('\\', '/')))
            .ToList();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
    }
}
