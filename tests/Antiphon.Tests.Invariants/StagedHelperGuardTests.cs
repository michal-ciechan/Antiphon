using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Operator, 2026-12-25: a test project does not copy a helper program into its output; the helper runs from its own output
/// folder (tests/Shared/TestHelpers.targets, TestHelperOutput). Only the listed files may still copy a built program, each
/// with its reason, and the retired <c>StagedHelper</c> item is refused everywhere. An ordinary ProjectReference, which
/// MSBuild copies once into the output root, is not a staged copy.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class StagedHelperGuardTests
{
    private const string PtyHost = "the detached pty-host relaunches its own native executable beside the runner, as in production; "
        + "a Linux build with UseAppHost=false has none";

    private static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["tests/Shared/OwnedPtyHost.targets"] = PtyHost,
        ["tests/Antiphon.E2E/Antiphon.E2E.csproj"] = PtyHost,
        ["tests/Antiphon.PtyHost.Tests/Antiphon.PtyHost.Tests.csproj"] = PtyHost,
        ["tests/Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj"] = PtyHost,
        ["tests/Antiphon.MarkdownPdf.Tests/Antiphon.MarkdownPdf.Tests.csproj"] =
            "a few files of one small program; FakeBrowserSolutionReleaseTests (CARD-1740) proves this copy",
    };

    [Test]
    public void No_test_project_copies_a_helper_program()
    {
        var root = Root();
        var copies = ProjectFiles(root).Where(file => Copies(XDocument.Load(Path.Combine(root, file)))).ToArray();
        copies.Except(Allowed.Keys).ShouldBeEmpty("run the helper from its own output folder: reference it with "
            + "ReferenceOutputAssembly=\"false\", import tests/Shared/TestHelpers.targets and ask TestHelperOutput for its path");
        Allowed.Keys.Except(copies).ShouldBeEmpty("listed, but copies nothing any more");
    }

    [Test]
    public void A_project_that_builds_helpers_records_where_they_are()
    {
        var root = Root();
        foreach (var file in ProjectFiles(root).Where(file => file.EndsWith(".Tests.csproj", StringComparison.Ordinal)))
        {
            var project = XDocument.Load(Path.Combine(root, file));
            var recorded = project.Descendants("Import").Any(import => ((string?)import.Attribute("Project"))?.EndsWith("TestHelpers.targets", StringComparison.Ordinal) == true);
            var compiled = project.Descendants("Compile").Any(item => ((string?)item.Attribute("Include"))?.EndsWith("TestHelperOutput.cs", StringComparison.Ordinal) == true);
            // The live Claude project compiles the locator only for a linked harness that names the fake.
            if (compiled && !file.Contains("LiveClaude", StringComparison.Ordinal))
                recorded.ShouldBeTrue(file + " compiles TestHelperOutput without importing TestHelpers.targets");
        }
    }

    [Test]
    [Arguments("""<Project><ItemGroup><StagedHelper Include="../A/A.csproj" Folder="a" /></ItemGroup></Project>""", true)]
    [Arguments("""<Project><Target Name="T"><Copy SourceFiles="@(X)" DestinationFolder="$(OutDir)x/" /></Target></Project>""", true)]
    [Arguments("""<Project><Target Name="T"><Exec Command="cp -r a b" /></Target></Project>""", true)]
    [Arguments("""<Project><ItemGroup><ProjectReference Include="../A/A.csproj" ReferenceOutputAssembly="false" /></ItemGroup></Project>""", false)]
    public void Recognizes_a_staged_copy(string project, bool expected) => Copies(XDocument.Parse(project)).ShouldBe(expected);

    private static bool Copies(XDocument project) => project.Descendants().Any(element => element.Name.LocalName switch
    {
        "StagedHelper" or "Copy" => true,
        "Exec" => Regex.IsMatch((string?)element.Attribute("Command") ?? "", @"^\s*(cp|xcopy|robocopy|copy)\s", RegexOptions.IgnoreCase),
        _ => false,
    });

    // Build outputs are never entered.
    private static IEnumerable<string> ProjectFiles(string root)
    {
        var pending = new Stack<string>([Path.Combine(root, "tests")]);
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateDirectories(directory))
                if (Path.GetFileName(child) is not ("bin" or "obj" or "node_modules") && !Path.GetFileName(child).StartsWith("bin-", StringComparison.Ordinal))
                    pending.Push(child);
            foreach (var file in Directory.EnumerateFiles(directory))
                if (file.EndsWith(".csproj", StringComparison.Ordinal) || file.EndsWith(".targets", StringComparison.Ordinal))
                    yield return Path.GetRelativePath(root, file).Replace('\\', '/');
        }
    }

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
