using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1016/ANT1017 (<see cref="TestFixtureCleanupAnalyzer"/>) on small sources. The rule is syntactic, as the source scan of
/// TestFixtureCleanupGuardTests was; that class now checks that every test project runs the analyzers.
/// </summary>
[Category("Unit")]
public sealed class TestFixtureCleanupAnalyzerTests
{
    // A real row: one raw delete of "timing" in the nightly golden tests.
    private const string RowPath = "tests/Antiphon.Tests.Scripts/Scripts/NightlyCoreGoldenTests.cs";

    private static async Task<string[]> Reported(string path, string body, bool gitFixture = true)
    {
        var source = $$"""
            using System.IO;

            public sealed class Cases
            {
                public void Run(string root, string timing, string other)
                {
            {{(gitFixture ? "        var repo = new ScratchGitRepo();" : "")}}
            {{body}}
                }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\" + path.Replace('/', '\\'));
        var compilation = CSharpCompilation.Create("Antiphon.Tests", [tree], [], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new TestFixtureCleanupAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start).Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage()
            .Split(';')[0]).ToArray();
    }

    [Test]
    [Arguments("raw", "Directory.Delete(root, true);", "root")]
    [Arguments("qualified", "System.IO.Directory.Delete(root, recursive: true);", "root")]
    [Arguments("named-first", "Directory.Delete(recursive: true, path: root);", "root")]
    [Arguments("directory-info", "new DirectoryInfo(root).Delete(true);", "new DirectoryInfo(root)")]
    public async Task A_raw_recursive_delete_in_a_git_fixture_file_is_reported(string name, string body, string target)
    {
        (await Reported("tests/Antiphon.Tests/Application/Cases.cs", body))
            .ShouldBe(["ANT1016 tests/Antiphon.Tests/Application/Cases.cs deletes " + target + " recursively"], name);
    }

    [Test]
    [Arguments("cleared", "ReadOnlyDirectory.ClearReadOnly(root);\nDirectory.Delete(root, true);")]
    [Arguments("normalized", "foreach (var file in Directory.EnumerateFiles(root, \"*\", SearchOption.AllDirectories))\n    File.SetAttributes(file, FileAttributes.Normal);\nDirectory.Delete(root, true);")]
    [Arguments("read-only-delete", "ReadOnlyDirectory.Delete(root);")]
    [Arguments("not-recursive", "Directory.Delete(root);")]
    [Arguments("other-path-cleared", "ReadOnlyDirectory.ClearReadOnly(root);\nDirectory.Delete(other, false);")]
    public async Task A_safe_or_non_recursive_delete_is_not_reported(string name, string body)
    {
        (await Reported("tests/Antiphon.Tests/Application/Cases.cs", body)).ShouldBeEmpty(name);
    }

    [Test]
    public async Task A_file_without_a_git_fixture_or_outside_tests_is_not_checked()
    {
        (await Reported("tests/Antiphon.Tests/Application/Plain.cs", "Directory.Delete(root, true);", gitFixture: false)).ShouldBeEmpty();
        (await Reported("server/Infrastructure/Cleanup.cs", "Directory.Delete(root, true);")).ShouldBeEmpty();
    }

    [Test]
    public async Task A_row_grants_its_count_of_deletes_and_reports_when_it_grants_more_than_the_file_makes()
    {
        (await Reported(RowPath, "Directory.Delete(timing, true);")).ShouldBeEmpty();
        (await Reported(RowPath, "Directory.Delete(timing, true);\nDirectory.Delete(timing, true);"))
            .ShouldBe(["ANT1016 " + RowPath + " deletes timing recursively"]);
        (await Reported(RowPath, "ReadOnlyDirectory.Delete(timing);"))
            .ShouldBe(["ANT1017 " + RowPath + " makes 0 raw recursive delete(s) of timing"]);
    }

    [Test]
    public void The_rows_are_unique_counted_and_explained()
    {
        TestFixtureCleanupAnalyzer.Allowed.Select(row => row.Path + " | " + row.Target).ShouldBeUnique();
        TestFixtureCleanupAnalyzer.Allowed.Where(row => !row.Path.StartsWith("tests/", StringComparison.Ordinal) || row.Count < 1
            || string.IsNullOrWhiteSpace(row.Reason)).Select(row => row.Path + " | " + row.Target).ShouldBeEmpty();
    }
}
