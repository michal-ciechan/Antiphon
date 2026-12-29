using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1862. The impacted-classes census reads the tree fresh on every run and keeps no state between runs. These were
/// scripts/test-selector-census.ps1 (deleted 2026-11-22 with the selector script, unit 4 of the remaining-ps1 plan); its
/// owned replay host and pwsh startup probe measured PowerShell only and are gone.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ImpactedClassesCensusTests
{
    private const string TestProject = "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";
    private const string Table = "{\"schema\":1,\"kinds\":[{\"id\":\"anchor\",\"globs\":[\"server/anchor.cs\"],\"classes\":[\"AnchorTests\"]}]}";

    [Test]
    public void The_runner_names_the_selector_sources()
    {
        ImpactedClassesRun.SelectorSources.ShouldBe(ImpactedClasses.SelectorFiles);
    }

    [Test]
    public void Changed_new_and_removed_declarations_are_read_fresh()
    {
        using var fixture = new Fixture();
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class InitialTests {}");
        var initial = fixture.Classes("tests/Antiphon.Tests/Changed.cs");
        initial.ShouldBe(["InitialTests"]);
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class ChangedTests {}");
        fixture.Classes("tests/Antiphon.Tests/Changed.cs").ShouldBe(["ChangedTests"]);
        initial.ShouldNotBe(["ChangedTests"], "the earlier run must not see the changed declaration");

        var beforeNew = fixture.Classes("tests/Antiphon.Tests/New.cs");
        fixture.Put("tests/Antiphon.Tests/New.cs", "public partial class NewTests {}");
        var added = fixture.Classes("tests/Antiphon.Tests/New.cs");
        added.ShouldBe(["NewTests"]);
        beforeNew.ShouldBeEmpty("the earlier run must not see the new declaration");

        File.Delete(Path.Combine(fixture.Root, "tests", "Antiphon.Tests", "New.cs"));
        fixture.Classes("tests/Antiphon.Tests/New.cs").ShouldBeEmpty();
        added.ShouldNotBeEmpty("the earlier run keeps the removed declaration");
    }

    [Test]
    public void A_class_declared_in_two_projects_selects_both()
    {
        using var fixture = new Fixture();
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class SharedTests {}");
        var before = fixture.Select("tests/Antiphon.Tests/Changed.cs");
        before.GetProperty("filters").GetArrayLength().ShouldBe(1);
        fixture.Put("tests/Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj", TestProject);
        fixture.Put("tests/Antiphon.SessionRunner.Tests/Same.cs", "public sealed class SharedTests {}");
        var selected = fixture.Select("tests/Antiphon.Tests/Changed.cs");
        Strings(selected, "classes").ShouldBe(["SharedTests"]);
        selected.GetProperty("filters").EnumerateArray().Select(row => row.GetProperty("project").GetString()).Order(StringComparer.Ordinal)
            .ShouldBe(["tests/Antiphon.SessionRunner.Tests", "tests/Antiphon.Tests"]);
    }

    [Test]
    public void Os_labels_of_the_index_are_read_fresh()
    {
        using var fixture = new Fixture();
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class SharedTests {}");
        fixture.Put("tests/derived-impact-index.json", "{\"schema\":1,\"edges\":[],\"cappedPaths\":[],\"windowsOnly\":[\"SharedTests\"],\"linuxOnly\":[]}");
        var windows = fixture.Select("tests/Antiphon.Tests/Changed.cs");
        Strings(windows, "classes").ShouldBeEmpty();
        windows.GetProperty("windowsFilters").GetRawText().ShouldContain("SharedTests");

        fixture.Put("tests/derived-impact-index.json", "{\"schema\":1,\"edges\":[],\"cappedPaths\":[],\"windowsOnly\":[],\"linuxOnly\":[\"SharedTests\"]}");
        var linux = fixture.Select("tests/Antiphon.Tests/Changed.cs");
        Strings(linux, "classes").ShouldBe(["SharedTests"]);
        linux.GetProperty("windowsFilters").GetArrayLength().ShouldBe(0, "the old Windows label must be gone");
        Strings(windows, "classes").ShouldNotBe(["SharedTests"]);
    }

    [Test]
    [Arguments("{\"schema\":2,\"kinds\":[]}", "root")]
    [Arguments("{\"schema\":1,\"kinds\":[{\"id\":\"bad-row\",\"globs\":[\"x\"],\"classes\":[\"MissingTests\"]}]}", "bad-row")]
    public void A_malformed_or_stale_table_is_refused_and_names_its_row(string table, string row)
    {
        using var fixture = new Fixture();
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class ChangedTests {}");
        var good = fixture.Run("tests/Antiphon.Tests/Changed.cs");
        good.Exit.ShouldBe(0, good.Text);
        fixture.Put("tests/impacted-classes.json", table);
        var refused = fixture.Run("tests/Antiphon.Tests/Changed.cs");
        refused.Exit.ShouldBe(1, refused.Text);
        using (var json = JsonDocument.Parse(refused.Stdout))
            json.RootElement.GetProperty("ok").GetBoolean().ShouldBeFalse();
        refused.Text[refused.Stdout.Length..].ShouldContain("impacted-classes table refused: " + row + ":");
    }

    // The census keeps nothing between scans: a second scan in this process sees the changed file, and the first
    // census is unchanged.
    [Test]
    public void Scans_in_one_process_share_no_state()
    {
        using var fixture = new Fixture();
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class InitialTests {}");
        var derive = new[] { new Regex("DowngradeToken") };
        var before = ImpactedClassesCensus.Scan(fixture.Root, derive);
        fixture.Put("tests/Antiphon.Tests/Changed.cs", "public sealed class ReentrantTests {} // DowngradeToken");
        var after = ImpactedClassesCensus.Scan(fixture.Root, derive);
        after.ClassesByFile["tests/Antiphon.Tests/Changed.cs"][0].ShouldBe("ReentrantTests");
        after.DerivedFiles.ShouldContain("tests/Antiphon.Tests/Changed.cs");
        before.DerivedFiles.ShouldNotContain("tests/Antiphon.Tests/Changed.cs", "the earlier census must stay as it was");
        before.ClassesByFile["tests/Antiphon.Tests/Changed.cs"].ShouldBe(["InitialTests"]);
    }

    [Test]
    public void Declarations_exclude_examples_and_include_real_syntax_forms()
    {
        using var fixture = new Fixture();
        const string path = "tests/Antiphon.Tests/Forms.cs";
        fixture.Put(path, """"
            [SomeAttribute] public class AttributedTests {}
            internal partial class PartialTests {}
            internal partial class PartialTests {}
            public class FirstOnLineTests {} public class SecondOnLineTests {}
            public record RecordTests {}
            /*
            public class CommentTests {}
            */
            public class Examples
            {
                private const string Text = """
                    public class RawTextTests {}
                    """;
            }
            """");
        var census = ImpactedClassesCensus.Scan(fixture.Root, []);
        census.ClassesByFile[path].ShouldBe(
            ["AttributedTests", "PartialTests", "FirstOnLineTests", "SecondOnLineTests", "RecordTests"]);
        census.FilesByClass.Keys.ShouldNotContain("RawTextTests");
        census.FilesByClass.Keys.ShouldNotContain("CommentTests");
    }

    [Test]
    public void Full_census_maps_declarations_in_both_directions_within_budget()
    {
        var clock = Stopwatch.StartNew();
        var census = ImpactedClassesCensus.Scan(RepoRoot(), []);
        clock.Stop();
        clock.ElapsedMilliseconds.ShouldBeLessThan(10000, "census of the real tree");
        census.ClassesByFile.Count.ShouldBeGreaterThan(100);
        const string delivery = "DispatchBaseWarningDeliveryE2ETests";
        const string deliveryFile = "tests/Antiphon.E2E/DispatchBaseWarningDeliveryE2ETests.cs";
        census.ClassesByFile[deliveryFile].ShouldContain(delivery);
        census.FilesByClass[delivery].ShouldBe([deliveryFile]);
        foreach (var (name, files) in census.FilesByClass)
            foreach (var file in files)
                census.ClassesByFile[file].ShouldContain(name);
    }

    private static List<string> Strings(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray().Select(item => item.GetString() ?? "").ToList();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }

    // A repository-shaped directory under the system temp with the anchor table and its class; no git.
    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = Directory.CreateTempSubdirectory("impacted-census-").FullName;
            Put("tests/impacted-classes.json", Table);
            Put("tests/Antiphon.Tests/Antiphon.Tests.csproj", TestProject);
            Put("tests/Antiphon.Tests/Anchor.cs", "public sealed class AnchorTests {}");
        }

        public string Root { get; }

        public void Put(string relative, string text)
        {
            var file = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        public (int Exit, string Stdout, string Text) Run(string changed) =>
            ImpactedClassesRun.Select(Root, "--path", changed, "--json");

        public JsonElement Select(string changed)
        {
            var ran = Run(changed);
            ran.Exit.ShouldBe(0, ran.Text);
            using var json = JsonDocument.Parse(ran.Stdout);
            return json.RootElement.Clone();
        }

        public List<string> Classes(string changed) => Strings(Select(changed), "classes");

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
