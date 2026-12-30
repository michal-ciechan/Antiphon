using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// TUnit can start After(Assembly) while the After(Class) of another class still runs (ClassTeardownTracker). A test project
/// that has an After(Class) and disposes the shared database therefore compiles the class hooks and disposes the database
/// through WebTestAssemblyBootstrap, which waits. Run ae84478d g80 failed without the wait, and the class that failed left
/// Antiphon.Tests before the wait did.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class ClassTeardownWaitGuardTests
{
    private const string Hooks = "ClassTeardownTrackerHooks.cs";

    private static readonly Regex ClassTeardown = new(
        @"^\s*\[[^\]\n]*\bAfter(?:Attribute)?\(\s*(?:[\w.]+\.)?Class\b", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex DisposesDatabase = new(
        @"\b(?:TestDbFixture|TestDbFixtureAssemblyHook|WebTestAssemblyBootstrap)\.DisposeAsync\b", RegexOptions.CultureInvariant);

    private static readonly Regex DisposesDirectly = new(@"\bTestDbFixture\.DisposeAsync\b", RegexOptions.CultureInvariant);

    // Texts of tests, such as the rows below, and comments are not code.
    private static readonly Regex StringsAndComments = new(
        "\"(?:\\\\.|[^\"\\\\\\n])*\"|//[^\\n]*", RegexOptions.CultureInvariant);

    [Test]
    public void A_project_with_class_teardowns_and_the_shared_database_waits_for_them()
    {
        var root = Root();
        var projects = Directory.EnumerateDirectories(Path.Combine(root, "tests"))
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.csproj"))
            .Select(project => (Name: Path.GetFileNameWithoutExtension(project), Files: Compiled(project))).ToArray();

        projects.Where(project => Needs(project.Files)).Select(project => project.Name).ShouldContain(
            "Antiphon.Server.LandDelivery.Tests", "the scan found the project of the run that failed");
        projects.SelectMany(project => Problems(project.Files).Select(problem => project.Name + ": " + problem)).ShouldBeEmpty();
    }

    [Test]
    [Arguments("waits", "[After(Class)]", "WebTestAssemblyBootstrap.DisposeAsync()", true, 0)]
    [Arguments("does not compile the hooks", "[After(Class)]", "WebTestAssemblyBootstrap.DisposeAsync()", false, 1)]
    [Arguments("disposes around the wait", "[After(Class)]", "TestDbFixture.DisposeAsync()", true, 1)]
    [Arguments("neither", "[Category(\"X\"), After(HookType.Class), Timeout(1)]", "TestDbFixture.DisposeAsync()", false, 2)]
    [Arguments("no class teardown", "[After(Test)]", "TestDbFixture.DisposeAsync()", false, 0)]
    [Arguments("only named in a comment", "// [After(Class)]", "TestDbFixture.DisposeAsync()", false, 0)]
    [Arguments("no shared database", "[After(Class)]", "Broker.DisposeAsync()", false, 0)]
    public void Recognizes_a_missing_wait(string project, string attribute, string teardown, bool hooks, int problems)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SomeTests.cs"] = "public class SomeTests\n{\n    " + attribute + "\n    public static Task Stop() => Task.CompletedTask;\n}\n",
            ["AssemblyHooks.cs"] = "    [After(Assembly)]\n    public static Task DisposeAsync() => " + teardown + ";\n",
        };
        if (hooks)
            files[Hooks] = "    [AfterEvery(Class)]\n";

        Problems(files.ToDictionary(file => file.Key, file => Code(file.Value), StringComparer.Ordinal)).Count.ShouldBe(problems, project);
    }

    private static bool Needs(IReadOnlyDictionary<string, string> files) =>
        files.Values.Any(ClassTeardown.IsMatch) && files.Values.Any(DisposesDatabase.IsMatch);

    private static IReadOnlyList<string> Problems(IReadOnlyDictionary<string, string> files)
    {
        var problems = new List<string>();
        if (!Needs(files))
            return problems;
        var teardowns = string.Join(", ", files.Where(file => ClassTeardown.IsMatch(file.Value)).Select(file => Path.GetFileName(file.Key)).Order(StringComparer.Ordinal));
        if (!files.Keys.Any(file => Path.GetFileName(file) == Hooks))
            problems.Add("has After(Class) in " + teardowns + " and does not compile tests/Antiphon.Tests/TestHelpers/" + Hooks);
        problems.AddRange(files.Where(file => DisposesDirectly.IsMatch(file.Value)).Select(file =>
            Path.GetFileName(file.Key) + " disposes TestDbFixture itself; call WebTestAssemblyBootstrap.DisposeAsync, which waits for After(Class) in " + teardowns));
        return problems;
    }

    // The project's own sources and the files that it links one by one.
    private static IReadOnlyDictionary<string, string> Compiled(string project)
    {
        var directory = Path.GetDirectoryName(project)!;
        var linked = XDocument.Load(project).Descendants("Compile").Select(item => (string?)item.Attribute("Include"))
            .Where(include => include is not null && !include.Contains('*') && !include.Contains("$(", StringComparison.Ordinal))
            .Select(include => Path.GetFullPath(Path.Combine(directory, include!.Replace('\\', '/')))).Where(File.Exists);
        return Sources(directory).Concat(linked).Distinct(StringComparer.Ordinal).ToDictionary(file => file, file => Code(File.ReadAllText(file)), StringComparer.Ordinal);
    }

    private static string Code(string source) => StringsAndComments.Replace(source, "");

    // Build outputs are never entered.
    private static IEnumerable<string> Sources(string root)
    {
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateDirectories(directory))
                if (Path.GetFileName(child) is not ("bin" or "obj" or "node_modules") && !Path.GetFileName(child).StartsWith("bin-", StringComparison.Ordinal))
                    pending.Push(child);
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
                yield return file;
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
