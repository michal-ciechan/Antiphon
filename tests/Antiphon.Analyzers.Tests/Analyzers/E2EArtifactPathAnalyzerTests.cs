using Antiphon.Analyzers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1031 (<see cref="E2EArtifactPathAnalyzer"/>) on E2E source fragments; the rule reads syntax, so they need not bind.
/// Moved from E2EArtifactPathGuardTests.
/// </summary>
[Category("Unit")]
public sealed class E2EArtifactPathAnalyzerTests
{
    private const string Probe = "tests/Antiphon.E2E/Probe.cs";
    private const string Message = "ANT1031 tests/Antiphon.E2E/Probe.cs writes under the repository's docs/; E2E output belongs in the ignored TestOutput tree (PlaywrightFixture.ScreenshotRoot)";

    private static Task<string[]> Reported(string path, string source) =>
        AnalyzerRun.Reported(new E2EArtifactPathAnalyzer(), "Antiphon.E2E", AnalyzerRun.Framework, [(path, source)], mayNotCompile: true);

    [Test]
    [Arguments("page.ScreenshotAsync(new PageScreenshotOptions { Path = output })")]
    [Arguments("var options = new PageScreenshotOptions { Path = output }; page.ScreenshotAsync(options)")]
    [Arguments("File.WriteAllTextAsync(output, text)")]
    [Arguments("Directory.CreateDirectory(Path.GetDirectoryName(output))")]
    public async Task A_docs_path_reaching_a_writer_is_reported(string writer)
    {
        var source = "class C { void M() { var repo = FindRepoRoot(); "
            + "var dir = Path.Combine(repo, \"docs\", \"screenshots\"); "
            + "var output = Path.Combine(dir, \"image.png\"); " + writer + "; } }";
        (await Reported(Probe, source)).ShouldBe([Message]);
    }

    [Test]
    public async Task Reads_comments_artifact_roots_temp_roots_and_child_trees_are_not_docs_writes()
    {
        (await Reported(Probe, """
            class C { void M() {
                // File.WriteAllText(Path.Combine(FindRepoRoot(), "docs", "x"), text);
                var input = Path.Combine(FindRepoRoot(), "docs", "x");
                File.ReadAllText(input);
                var output = Path.Combine(PlaywrightFixture.ScreenshotRoot, "x.png");
                page.ScreenshotAsync(new PageScreenshotOptions { Path = output });
                File.WriteAllText(Path.Combine(tempRoot, "docs", "x"), text);
                var scratch = Path.Combine(FindRepoRoot(), ".antiphon", "acceptance");
                File.WriteAllText(Path.Combine(scratch, "docs", "x"), text);
                File.WriteAllText(output, File.ReadAllText(input));
            } void Other() {
                var input = Path.Combine(PlaywrightFixture.ScreenshotRoot, "other.png");
                page.ScreenshotAsync(new PageScreenshotOptions { Path = input });
            } }
            """)).ShouldBeEmpty();
    }

    [Test]
    public async Task A_field_carries_its_kind_and_other_test_projects_are_not_checked()
    {
        const string Field = """
            class C {
                static readonly string Docs = Path.Combine(RepositoryRoot(), "docs/e2e");
                void M() => File.WriteAllBytes(Path.Combine(Docs, "trace.zip"), bytes);
            }
            """;
        (await Reported(Probe, Field)).ShouldBe([Message]);
        (await Reported("tests/Antiphon.Tests/Probe.cs", Field)).ShouldBeEmpty();
    }
}
