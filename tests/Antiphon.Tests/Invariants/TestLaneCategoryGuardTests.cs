using System.Collections.Immutable;
using System.Xml.Linq;
using Antiphon.Analyzers;
using Antiphon.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0110 S7': every test class is tagged Unit xor Integration so the category-filter fast lane cannot silently rot.
/// The compiler checks it (ANT1004, src/Antiphon.Analyzers/TestLaneCategoryAnalyzer.cs) in every project listed here, so a
/// class with neither or both fails the build by name. This class proves each lane project runs the rule, and tests the
/// rule on small compilations. The class and its first two method names stay: the merge qualification preflight
/// (scripts/lib/Antiphon.Nightly/QualificationInvariantPreflight.cs) selects those two methods.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class TestLaneCategoryGuardTests
{
    /// <summary>The test projects whose classes must sit in exactly one lane. A new test project joins the list.</summary>
    internal static readonly string[] LaneProjects =
    [
        "Antiphon.Tests",
        "Antiphon.Tests.Scripts",
        "Antiphon.Tests.Invariants",
        "Antiphon.Tests.AssemblyCensus",
        "Antiphon.Tests.Tui",
        "Antiphon.Server.Git.Tests",
        "Antiphon.Server.Review.Tests",
        "Antiphon.HostCleanup.Tests",
        "Antiphon.Server.Byoa.Tests",
        "Antiphon.Server.TeamHome.Tests",
        "Antiphon.Server.ApiSettings.Tests",
        "Antiphon.Server.ApiKeys.Tests",
        "Antiphon.Server.AgentTui.Tests",
        "Antiphon.Server.Hosting.Tests",
        "Antiphon.Server.PhoneHome.Tests",
        "Antiphon.Server.SessionQueue.Tests",
        "Antiphon.Server.ReviewWeb.Tests",
        "Antiphon.Server.Routing.Tests",
        "Antiphon.Server.Channels.Tests",
        "Antiphon.Server.Distillation.Tests",
        "Antiphon.Server.Quotas.Tests",
        "Antiphon.Server.Boot.Tests",
        "Antiphon.Server.WorktreeCleanup.Tests",
        "Antiphon.Server.HeldEvents.Tests",
        "Antiphon.Server.WorkspacePaths.Tests",
        "Antiphon.Server.ReceiptScan.Tests",
        "Antiphon.Server.TaskProgress.Tests",
        "Antiphon.Server.Specialists.Tests",
        "Antiphon.Server.Settings.Tests",
        "Antiphon.Server.Orchestrator.Tests",
        "Antiphon.Server.TrackerSync.Tests",
        "Antiphon.Server.CapacityRecovery.Tests",
        "Antiphon.Server.DataRetention.Tests",
        "Antiphon.Server.OutboundDelivery.Tests",
        "Antiphon.Server.ContextCompaction.Tests",
        "Antiphon.Server.Cards.Tests",
        "Antiphon.Server.Notifications.Tests",
        "Antiphon.Server.AgentInstructions.Tests",
        "Antiphon.Server.Workflows.Tests",
        "Antiphon.Server.LandDelivery.Tests",
        "Antiphon.Server.LandProtocol.Tests",
        "Antiphon.Server.LandCleanup.Tests",
        "Antiphon.Server.Projects.Tests",
        "Antiphon.Server.RemoteControl.Tests",
        "Antiphon.Server.Herdr.Tests",
        "Antiphon.Server.Attention.Tests",
        "Antiphon.Server.RunnerCapacity.Tests",
    ];

    [Test]
    public void every_test_class_is_tagged_unit_xor_integration()
    {
        var repo = DockerStackDocuments.RepoRoot;
        var unwired = new List<string>();
        foreach (var project in LaneProjects)
        {
            var path = Path.Combine(repo, "tests", project, project + ".csproj");
            File.Exists(path).ShouldBeTrue(path);
            var document = XDocument.Load(path);
            var analyzers = document.Descendants("ProjectReference")
                .Where(reference => ((string?)reference.Attribute("Include"))?.Replace('\\', '/')
                    .EndsWith("/src/Antiphon.Analyzers/Antiphon.Analyzers.csproj", StringComparison.Ordinal) == true)
                .ToArray();
            if (analyzers.Length != 1 || (string?)analyzers[0].Attribute("OutputItemType") != "Analyzer"
                || analyzers[0].AncestorsAndSelf().Any(element => element.Attribute("Condition") is not null))
                unwired.Add(project + ": needs one unconditional ProjectReference to src/Antiphon.Analyzers with OutputItemType=\"Analyzer\"");
            if (document.Descendants().Any(element => element.Name.LocalName is "RunAnalyzers" or "RunAnalyzersDuringBuild"))
                unwired.Add(project + ": sets RunAnalyzers");
        }

        unwired.ShouldBeEmpty("lane projects the compiler does not check (ANT1004):\n" + string.Join("\n", unwired));
    }

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var tunit = typeof(TestAttribute).Assembly;
        var names = new[] { "System.Private.CoreLib", "System.Runtime", "netstandard", tunit.GetName().Name! }
            .Concat(tunit.GetReferencedAssemblies().Select(name => name.Name!)).Distinct(StringComparer.OrdinalIgnoreCase);
        return names.Where(platform.ContainsKey).Select(name => (MetadataReference)MetadataReference.CreateFromFile(platform[name])).ToArray();
    });

    /// <summary>The messages ANT1004 reports for the source, in source order.</summary>
    private static async Task<string[]> Reported(string source, bool withTUnit = true)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\tests\Lane\Cases.cs");
        var references = withTUnit ? References.Value : References.Value.Where(reference => !reference.Display!.Contains("TUnit", StringComparison.Ordinal));
        var compilation = CSharpCompilation.Create("Antiphon.Lane.Tests", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        if (withTUnit)
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new TestLaneCategoryAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == TestLaneCategoryAnalyzer.Id && diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start).Select(diagnostic => diagnostic.GetMessage()).ToArray();
    }

    [Test]
    public async Task A_class_in_one_lane_is_not_reported()
    {
        (await Reported("""
            using TUnit.Core;
            [Category("Unit")] public sealed class FastTests { [Test] public void Case() { } [Test, Category("Unit")] public void Again() { } }
            [Category("Integration")] public class SlowTests { [Test] [Arguments(1)] public void Case(int n) { } }
            [Category("Integration")] [Category("RepositoryInvariant")] public class GuardTests { [Test] public void Case() { } }
            public class NotATestClass { public void Case() { } }
            public abstract class BaseTests { [Test] public void Inherited() { } }
            """)).ShouldBeEmpty();
    }

    [Test]
    public async Task source_census_reports_the_real_untagged_class_among_fixture_text()
    {
        // Class text inside strings and comments is not a class; the nested class is reported on its own.
        (await Reported(""""
            using TUnit.Core;
            public class Fixtures
            {
                private const string Raw = """
                    public class RawFixture
                    {
                        [Test]
                        public void Case() { }
                    }
                    """;
                private const string Verbatim = @"
                    public class VerbatimFixture
                    {
                        [Test]
                        public void Case() { }
                    }";
            }
            /*
            public class CommentFixture
            {
                [Test]
                public void Case() { }
            }
            */
            public sealed class UntaggedTests
            {
                public sealed class Fixture { }

                [Test]
                public void Case() { }

                public sealed class NestedTests
                {
                    [Test]
                    public void NestedCase() { }
                }
            }
            """")).ShouldBe([
            "Test class UntaggedTests has neither a Unit nor an Integration category; the fast lanes pick classes by [Category(\"Unit\")] or [Category(\"Integration\")]",
            "Test class UntaggedTests.NestedTests has neither a Unit nor an Integration category; the fast lanes pick classes by [Category(\"Unit\")] or [Category(\"Integration\")]",
        ]);
    }

    [Test]
    public async Task Both_lanes_or_a_method_in_the_other_lane_is_reported()
    {
        var reported = await Reported("""
            using TUnit.Core;
            [Category("Unit"), Category("Integration")] public class BothTests { [Test] public void Case() { } }
            [Category("Unit")] public class MixedUnitTests { [Test, Category("Integration")] public void Case() { } }
            [Category("Integration")] public class MixedIntegrationTests { [Test] [Category("Unit")] public void Case() { } }
            """);
        reported.Select(message => message.Split(';')[0]).ShouldBe([
            "Test class BothTests is tagged both Unit and Integration",
            "Test class MixedUnitTests is a Unit class with an Integration test method",
            "Test class MixedIntegrationTests is an Integration class with a Unit test method",
        ]);
    }

    [Test]
    public async Task Classes_the_text_census_skipped_are_checked()
    {
        // The census read only "public class" and "public sealed class" with a standalone [Test] list.
        var reported = await Reported("""
            using TUnit.Core;
            using Lane = TUnit.Core.CategoryAttribute;
            public partial class PartialTests { [Test, Arguments(1)] public void Case(int n) { } }
            internal sealed class InternalTests { [Test] public void Case() { } }
            [Lane("Unit")] public partial class SplitTests { [Test] public void Case() { } }
            public partial class SplitTests { [Test] public void Other() { } }
            """);
        reported.Select(message => message.Split(';')[0]).ShouldBe([
            "Test class PartialTests has neither a Unit nor an Integration category",
            "Test class InternalTests has neither a Unit nor an Integration category",
        ]);
    }

    [Test]
    public async Task A_project_without_TUnit_reports_nothing()
    {
        (await Reported("public class Tests { public void Case() { } }", withTUnit: false)).ShouldBeEmpty();
    }
}
