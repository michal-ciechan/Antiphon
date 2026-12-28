using Antiphon.Nightly;
using Shouldly;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class ReleaseTestPlacementTests
{
    [Test]
    [Arguments("IsWindows()", "Windows test")]
    [Arguments("NativeWindowsGate.Require(\"native\")", "Windows gate")]
    [Arguments("Console.ReadKey()", "console")]
    [Arguments("CreateJobObject()", "job object")]
    [Arguments("Run(\"cmd.exe\")", "Windows program")]
    [Arguments("Open(@\"C:\\temp\")", "Windows path")]
    [Arguments("Open(FileShare.ReadWrite)", "file sharing")]
    [Arguments("CreatePseudoConsole()", "Windows native API")]
    public void Finds_the_signal_on_the_test_class(string expression, string signal)
    {
        var type = Source("class ExampleTests { [Test] void Run() { " + expression + "; } }");
        type.WindowsSignal.ShouldStartWith(signal);
        Place(type, linuxPassed: true).Platform.ShouldBe("windows");
    }

    [Test]
    public void Follows_partial_classes_base_classes_fixtures_helpers_and_linked_product()
    {
        var source = new Dictionary<string, string>
        {
            ["tests/Suite/Example.cs"] = "partial class ExampleTests : Base { [Test] void Run() {} }",
            ["tests/Suite/Partial.cs"] = "partial class ExampleTests(Fixture fixture) {}",
            ["tests/Support/Base.cs"] = "class Base { Helper value; }",
            ["tests/Support/Fixture.cs"] = "class Fixture { public void Setup() => Helper.Open(); }",
            ["tests/Support/Helper.cs"] = "class Helper { public static void Open() => _ = FileShare.None; }",
            ["tests/Suite/Product.cs"] = "class ProductTests { [Test] void Run() {} }",
            ["server/Product.cs"] = "class Product { void Run() => Process.Start(\"cmd.exe\"); }",
        };
        var classes = ReleasePlacementSources.Scan(source, new Dictionary<string, List<string>>
        {
            ["server/Product.cs"] = ["ProductTests"],
        }).ToDictionary(row => row.Class.Name, row => row.Class);
        classes["ExampleTests"].WindowsSignal.ShouldBe("file sharing in tests/Support/Helper.cs");
        classes["ProductTests"].WindowsSignal.ShouldBe("Windows program in server/Product.cs");
    }

    [Test]
    public void Does_not_follow_a_same_named_helper_in_an_unrelated_namespace()
    {
        var source = new Dictionary<string, string>
        {
            ["tests/Suite/Example.cs"] = "using Support; namespace Suite; class ExampleTests { [Test] void Run() => Helper.Open(); }",
            ["tests/Suite/Helper.cs"] = "namespace Support; class Helper { public static void Open() {} }",
            ["tests/Other/Helper.cs"] = "namespace Other; class Helper { public static void Open() => _ = FileShare.None; }",
            ["tests/Other/Nested.cs"] = "namespace Support; class Container { private class Helper { public static void Open() => Process.Start(\"cmd.exe\"); } }",
        };
        var row = ReleasePlacementSources.Scan(source, new Dictionary<string, List<string>>()).Single();
        row.Class.WindowsSignal.ShouldBeNull();
        Place(row.Class, linuxPassed: true).Platform.ShouldBe("either");
    }

    [Test]
    public void Defaults_to_Windows_until_compiled_discovery_and_Linux_green_agree()
    {
        var type = Source("class ExampleTests { [Test, Arguments(1), Arguments(2)] void Run(int value) {} }");
        Place(type, compiled: false, linuxPassed: true).Platform.ShouldBe("windows");
        Place(type).Reason.ShouldContain("Linux");
        var proved = Place(type, linuxPassed: true);
        proved.Platform.ShouldBe("either");
        proved.Cases.ShouldBe(2);
    }

    [Test]
    public void Uses_platform_markers_and_exclusions_without_losing_mixed_classes()
    {
        var linux = Source("[NativeLinuxOnly] class ExampleTests { [Test] void Run() {} }");
        Place(linux).Platform.ShouldBe("linux");
        Place(Source("[WindowsOnly] class ExampleTests { [Test] void Run() {} }")).Platform.ShouldBe("windows");
        var marked = Source("[HasWindowsSpecifics] class ExampleTests { [Test] void Run() {} }");
        Place(marked, linuxPassed: true).Reason.ShouldContain("HasWindowsSpecifics");
        var unmarked = Source("class ExampleTests { [Test] void Run() {} [Test] void More() {} }");
        Place(unmarked, exclusion: new ProfileExclusion { Class = "ExampleTests", Platform = "windows" }).Platform.ShouldBe("linux");
        Place(unmarked, exclusion: new ProfileExclusion { Class = "ExampleTests", Platform = "linux" }).Platform.ShouldBe("windows");
        Place(unmarked, exclusion: new ProfileExclusion
        {
            Class = "ExampleTests", Platform = "windows", Methods = ["Run"],
        }).Reason.ShouldContain("split");
        Place(unmarked, exclusion: new ProfileExclusion { Class = "ExampleTests" }).Platform.ShouldBe("none");
        Place(unmarked, suite: "session-runner", linuxPassed: true).Reason.ShouldContain("suite");
    }

    [Test]
    [Arguments("PlanCheckpointClassSelectionGuardTests", "Directory.GetFiles(stagedHost, \"*.dll\")")]
    [Arguments("ReviewStateTemplateTests", "Check(\"\"\"\nfirst\nsecond\n\"\"\")")]
    public void Shows_the_historical_misses_without_claiming_a_signal(string name, string body)
    {
        var type = Source("class " + name + " { [Test] void Run() { " + body + "; } }");
        var row = Place(type);
        row.Class.ShouldBe(name);
        row.WindowsSignal.ShouldBeNull();
        row.Platform.ShouldBe("windows");
        row.Reason.ShouldContain("no Windows signal");
    }

    [Test]
    public void Ignores_a_signal_that_only_appears_in_a_comment()
    {
        var type = Source("class ExampleTests { [Test] void Run() { /* cmd.exe and FileShare */ } }");
        type.WindowsSignal.ShouldBeNull();
        Place(type, linuxPassed: true).Platform.ShouldBe("either");
    }

    private static PlacementClass Source(string text) =>
        ReleasePlacementSources.Scan(new Dictionary<string, string> { ["tests/Suite/Example.cs"] = text },
            new Dictionary<string, List<string>>()).Single().Class;

    private static PlacementRow Place(PlacementClass test, bool compiled = true, bool linuxPassed = false,
        ProfileExclusion? exclusion = null, string suite = "fixture") =>
        ReleaseTestPlacement.Place(suite, test, exclusion is null ? [] : [exclusion], true, compiled, linuxPassed);
}
