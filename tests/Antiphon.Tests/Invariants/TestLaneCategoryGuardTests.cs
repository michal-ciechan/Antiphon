using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Antiphon.Analyzers;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0110 S7': every test class is tagged Unit xor Integration so the category-filter fast lane cannot silently rot.
/// The compiler checks it (ANT1004, src/Antiphon.Analyzers/TestLaneCategoryAnalyzer.cs) in every lane project
/// (TestLaneCategoryAnalyzer.LaneAssemblies), so a class with neither or both fails the build by name. This class proves each lane project runs the rule, and tests the
/// rule on small compilations. The class and its first two method names stay: the merge qualification preflight
/// (scripts/lib/Antiphon.Nightly/QualificationInvariantPreflight.cs) selects those two methods.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class TestLaneCategoryGuardTests
{

    [Test]
    public void every_test_class_is_tagged_unit_xor_integration()
    {
        var repo = DockerStackDocuments.RepoRoot;
        var unwired = new List<string>();
        foreach (var project in TestLaneCategoryAnalyzer.LaneAssemblies.Order(StringComparer.Ordinal))
        {
            var path = Path.Combine(repo, "tests", project, project + ".csproj");
            File.Exists(path).ShouldBeTrue(path);
            var document = XDocument.Load(path);
            // The rule holds in a compilation by its assembly name: the project's own, never renamed.
            if (document.Descendants("AssemblyName").Any(name => name.Value != project))
                unwired.Add(project + ": its AssemblyName differs from the project name TestLaneCategoryAnalyzer.LaneAssemblies lists");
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
    private static async Task<string[]> Reported(string source, bool withTUnit = true, string assembly = "Antiphon.Tests")
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\tests\Lane\Cases.cs");
        var references = withTUnit ? References.Value : References.Value.Where(reference => !reference.Display!.Contains("TUnit", StringComparison.Ordinal));
        var compilation = CSharpCompilation.Create(assembly, [tree], references,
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

    [Test]
    public async Task A_project_outside_the_lanes_is_not_checked()
    {
        // Every test project runs the analyzers (for TestFixtureCleanupAnalyzer and others); the lane rule holds in the lanes.
        (await Reported("""
            using TUnit.Core;

            public sealed class UntaggedTests
            {
                [Test] public void Case() { }
            }
            """, assembly: "Antiphon.E2E")).ShouldBeEmpty();
    }

    /// <summary>
    /// The Unit lane starts PostgreSQL when a selected test or its Before/After hook reaches a default-store member.
    /// This names those Unit classes, using the same walk as the assembly hook, and does not touch the store itself.
    /// </summary>
    [Test]
    public void No_unit_class_reaches_the_shared_store()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var reaching = new List<string>();
        foreach (var type in CheckpointLaneCensus.LoadableTypes(typeof(TestLaneCategoryGuardTests).Assembly)
                     .OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (type.IsGenericTypeDefinition)
                continue;
            foreach (var initializer in type.GetMethods(flags).Where(IsModuleInitializer))
            {
                if (SharedStoreWarmup.ReachesDefaultStore(initializer))
                    reaching.Add((type.FullName ?? type.Name) + "." + initializer.Name);
            }

            if (!HasCategory(type, "Unit") || HasCategory(type, "Integration"))
                continue;
            if (TestsOrHooks(type, flags).Any(SharedStoreWarmup.ReachesDefaultStore))
                reaching.Add(type.FullName ?? type.Name);
        }

        reaching.ShouldBeEmpty(
            "Unit classes whose tests, hooks, or module initializers reach the shared PostgreSQL fixture:\n"
            + string.Join("\n", reaching));
    }

    private static bool HasCategory(Type type, string name) =>
        type.GetCustomAttributes<CategoryAttribute>(inherit: false)
            .Any(attribute => string.Equals(attribute.Category, name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<MethodInfo> TestsOrHooks(Type type, BindingFlags flags)
    {
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            foreach (var method in current.GetMethods(flags))
            {
                if (method.GetCustomAttributes(inherit: false).Any(attribute => attribute is TestAttribute or BeforeAttribute or AfterAttribute))
                    yield return method;
            }
        }
    }

    private static bool IsModuleInitializer(MethodInfo method) =>
        method.IsStatic && Attribute.IsDefined(method, typeof(ModuleInitializerAttribute), inherit: false);
}
