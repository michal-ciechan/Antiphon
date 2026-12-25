using Antiphon.Tests.Infrastructure;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Antiphon.Resilience;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Resilience.Tests.Invariants;

/// <summary>
/// CARD-1829. The seven Resilience classes leave <c>Antiphon.Tests</c> for
/// <c>Antiphon.Resilience.Tests</c>. Namespaces stay. The mirror's assembly hook
/// is local, because a <c>[Before(Assembly)]</c> in another assembly does not fire here.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class ResilienceAssemblyTests
{
    private static readonly string[] MovedClasses =
    [
        "DatabaseReadResilienceTests",
        "HttpReadResilienceTests",
        "HttpResilienceRegistrationTests",
        "ResilienceBudgetTests",
        "ResilienceCircuitTests",
        "ResilienceOptionsAndTelemetryTests",
        "ResiliencePredicateTests",
    ];

    [Test]
    public void Mirror_holds_the_resilience_tests()
    {
        typeof(ResilienceBudget).Assembly.GetName().Name.ShouldBe("Antiphon.Resilience");

        var root = RepositoryRoot();
        var project = Path.Combine(root, "tests", "Antiphon.Resilience.Tests", "Antiphon.Resilience.Tests.csproj");
        File.Exists(project).ShouldBeTrue(project);
        var references = ProjectReferences(project);
        references.ShouldContain(include =>
            include.Contains("Antiphon.Resilience.csproj", StringComparison.Ordinal)
            && !include.Contains("Antiphon.Resilience.Tests", StringComparison.Ordinal));

        var production = Path.Combine(root, "src", "Antiphon.Resilience", "Antiphon.Resilience.csproj");
        File.ReadAllText(production).ShouldContain("Antiphon.Resilience.Tests");

        var mirror = SourceFiles(Path.Combine(root, "tests", "Antiphon.Resilience.Tests"));
        var antiphon = SourceFiles(Path.Combine(root, "tests", "Antiphon.Tests"));
        foreach (var name in MovedClasses)
        {
            CountClass(mirror, name).ShouldBe(1, name);
            CountClass(antiphon, name).ShouldBe(0, name);
        }

        CountClass(mirror, "ResilienceTestHost").ShouldBe(1);
        CountClass(antiphon, "ResilienceTestHost").ShouldBe(0);
        CountClass(mirror, "ResilienceAssemblyTests").ShouldBe(1);
        CountClass(antiphon, "ResilienceAssemblyTests").ShouldBe(0);
        CountClass(antiphon, "StaleWorkingTranscriptWatchdogTests").ShouldBe(1);
        CountClass(mirror, "StaleWorkingTranscriptWatchdogTests").ShouldBe(0);
        File.Exists(Path.Combine(root, "tests", "Antiphon.E2E", "Fixtures", "PipelineContractScenario.cs")).ShouldBeTrue();

        const string ns = "namespace Antiphon.Tests.Infrastructure.Resilience;";
        foreach (var name in MovedClasses)
        {
            var file = mirror.Single(path => CountClass([path], name) == 1);
            File.ReadAllText(file).ShouldContain(ns);
        }

        // CARD-2730: which tests, not how many. Every [Test] written in the mirror is a test of this build (none
        // left out of it, none compiled twice) and none is also a test of Antiphon.Tests. Adding a test needs no edit.
        var written = TestNames(mirror);
        written.ShouldBe(CompiledTestNames());
        TestNames(antiphon).Intersect(written, StringComparer.Ordinal).ShouldBeEmpty();
    }

    [Test]
    public void Assembly_hook_is_local_to_the_mirror()
    {
        var root = RepositoryRoot();
        var path = Path.Combine(root, "tests", "Antiphon.Resilience.Tests", "AssemblyHooks.cs");
        File.Exists(path).ShouldBeTrue(path);
        var text = File.ReadAllText(path);
        text.ShouldContain("[Before(Assembly)]");
        text.ShouldContain("[After(Assembly)]");
        text.ShouldContain("ProductionRunnerGuard.PointEveryProgramBootAwayFromTheProductionRunner");
        text.ShouldContain("PtyBackendEnvGuard.ClearInheritedPtyBackend");
        text.ShouldContain("CheckpointTempRootSweep");
        text.ShouldContain("TestDbFixture.InitializeAsync");
        text.ShouldContain("TestDbFixture.DisposeAsync");
        // Antiphon.Tests has its own AssemblyHooks since P0-T3 (local hooks per assembly); the mirror's hook stays its own:
        // exactly one in the mirror, and the main suite does not compile the mirror's file.
        CountClass(SourceFiles(Path.Combine(root, "tests", "Antiphon.Resilience.Tests")), "AssemblyHooks").ShouldBe(1);
        File.ReadAllText(Path.Combine(root, "tests", "Antiphon.Tests", "Antiphon.Tests.csproj"))
            .ShouldNotContain("Antiphon.Resilience.Tests\\AssemblyHooks.cs");
    }

    private static string[] ProjectReferences(string path) =>
        XDocument.Load(path)
            .Descendants()
            .Where(element => element.Name.LocalName == "ProjectReference")
            .Select(element => (string?)element.Attribute("Include") ?? "")
            .ToArray();

    private static string[] SourceFiles(string directory)
    {
        if (!Directory.Exists(directory))
            return [];
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" || name.StartsWith("bin-", StringComparison.Ordinal))
                    continue;
                pending.Push(child);
            }

            foreach (var file in Directory.EnumerateFiles(current, "*.cs"))
                files.Add(file);
        }

        return files.ToArray();
    }

    /// <summary>The name of each method under a <c>[Test]</c> line, in order, with repeats.</summary>
    private static string[] TestNames(IEnumerable<string> files)
    {
        var names = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim() != "[Test]")
                    continue;
                var signature = lines.Skip(i + 1).Select(line => line.Trim())
                    .First(line => line.Length > 0 && !line.StartsWith('[') && !line.StartsWith("//", StringComparison.Ordinal));
                names.Add(Regex.Match(signature, @"(\w+)\s*\(").Groups[1].Value);
            }
        }

        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] CompiledTestNames() =>
        typeof(ResilienceAssemblyTests).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.IsDefined(typeof(TestAttribute), inherit: false))
            .Select(method => method.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static int CountClass(IEnumerable<string> files, string name)
    {
        // The owner-map fixture embeds sample declarations in string arguments.
        var declaration = new Regex(
            $@"^\s*(?:(?:public|internal|protected|private|file|abstract|sealed|static|partial|unsafe|new|record)\s+)*class\s+{Regex.Escape(name)}\b");
        return files.Sum(file => ClassLines.GetOrAdd(file, path => File.ReadLines(path)
            .Where(line => line.Contains("class", StringComparison.Ordinal)).ToArray()).Count(line => declaration.IsMatch(line)));
    }

    /// <summary>The lines of each source file that can declare a class, read once: every count asks about the same files.</summary>
    private static readonly ConcurrentDictionary<string, string[]> ClassLines = new(StringComparer.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
