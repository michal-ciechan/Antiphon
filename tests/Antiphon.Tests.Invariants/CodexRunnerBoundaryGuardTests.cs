using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Codex boundary in the session runner (owner decision 2026-12-01, Herdr/Codex extraction slices 14 and 15;
/// docs/agent-kinds.md section 6 "Codex boundary", runner part). Since slice 15 the runner's Codex code is its own
/// assembly, <c>src/Antiphon.SessionRunner.Codex</c>, which references <c>src/Antiphon.SessionRunner.Abstractions</c>
/// and never the runner; the runner references both. The compiler checks the code side (RunnerBoundaryAnalyzer,
/// ANT1023, ANT1024 and ANT1027, unit-tested in tests/Antiphon.Tests/Analyzers): runner code names a Codex type only
/// through the ports or an allow-list row, and holds no Codex-named type or file. This class checks the project files.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CodexRunnerBoundaryGuardTests
{
    private const string CodexProject = "src/Antiphon.SessionRunner.Codex/Antiphon.SessionRunner.Codex.csproj";
    private const string AbstractionsProject = "src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj";
    private const string RunnerProject = "src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj";

    [Test]
    public void Codex_project_and_abstractions_never_reference_the_runner()
    {
        var root = RepoRoot();
        ProjectReferences(root, AbstractionsProject).ShouldNotContain(name =>
            name.StartsWith("Antiphon.SessionRunner", StringComparison.Ordinal) && name != "Antiphon.SessionRunner.Contracts",
            "the abstractions sit below the runner and its Codex backend");
        var codex = ProjectReferences(root, CodexProject);
        codex.ShouldNotContain("Antiphon.SessionRunner", "the Codex backend reaches the runner through its ports");
        codex.ShouldNotContain("Antiphon.SessionRunner.Herdr", "the Codex backend names no Herdr type");
        codex.ShouldContain("Antiphon.SessionRunner.Abstractions");
        var runner = ProjectReferences(root, RunnerProject);
        runner.ShouldContain("Antiphon.SessionRunner.Codex");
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
