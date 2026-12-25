using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Codex boundary in the session runner (owner decision 2026-12-01, Herdr/Codex extraction slices 14 and 15;
/// docs/agent-kinds.md §6 "Codex boundary", runner part). Since slice 15 the runner's Codex code is its own
/// assembly, <c>src/Antiphon.SessionRunner.Codex</c> (the former runner <c>Codex*.cs</c> and <c>ICodex*.cs</c>
/// files and the <c>A2A/</c> folder, the headless <c>codex exec</c> endpoint), which references
/// <c>src/Antiphon.SessionRunner.Abstractions</c> and never the runner; the runner references both. Runner code
/// (<c>src/Antiphon.SessionRunner</c> and the abstractions) reaches Codex only through the ports:
/// <c>ICodexRunnerBackend</c> (what the runner calls), <c>ICodexQuotaProbe</c> (the dispatcher's quota read) and
/// <c>ICodexPhoneHomeSettings</c> (what the probes read from the runner's phone-home settings, implemented by
/// the runner). A reference is an identifier naming a runner Codex type: every type the Codex project declares
/// whose name starts with <c>Codex</c> or <c>ICodex</c>, except the ports. Codex-named types declared in
/// <c>Antiphon.SessionRunner.Contracts</c> (wire DTOs, problem types) are the wire boundary and not counted.
/// Any reference from runner code must have a row in <c>codex-runner-boundary-allowlist.txt</c>; a row whose
/// reference has gone fails too, so the list only shrinks. Runner code may not declare a Codex-named type, hold a
/// <c>Codex*.cs</c> or <c>ICodex*.cs</c> file or an <c>A2A/</c> folder. Comments, doc comments, strings and
/// declarations of the same name are not references (the same syntax scan as
/// <see cref="HerdrRunnerBoundaryGuardTests"/>).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CodexRunnerBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/codex-runner-boundary-allowlist.txt";
    private const string CodexProjectDirectory = "src/Antiphon.SessionRunner.Codex";
    private const string CodexProject = CodexProjectDirectory + "/Antiphon.SessionRunner.Codex.csproj";
    private const string AbstractionsProject = "src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj";
    private const string RunnerProject = "src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj";

    /// <summary>The runner code the guard scans: the runner and the abstractions it shares with the backend.</summary>
    private static readonly string[] RunnerDirectories = ["src/Antiphon.SessionRunner", "src/Antiphon.SessionRunner.Abstractions"];

    /// <summary>The ports: runner code may name these.</summary>
    internal static readonly string[] Ports = ["ICodexRunnerBackend", "ICodexQuotaProbe", "ICodexPhoneHomeSettings"];

    /// <summary>The names the slice-14 brief lists, plus the backend; the declared census must still contain each one.</summary>
    internal static readonly string[] NamedCodexTypes =
    [
        "CodexWindowsLaunchPolicy", "CodexTranscriptTailer", "CodexRolloutProbe", "CodexTranscriptNormalizer",
        "CodexAuthProbe", "CodexCliVersionProbe", "CodexCliVersionRoutes", "CodexCliVersionRefreshService",
        "CodexCliVersionSettings", "CodexLaunchException", "CodexLaunchProblemMapper",
        "CodexSubscriptionUsageProbe", "CodexQuotaProbeSettings", "CodexRunnerBackend", "CodexRunnerComposition",
        "CodexA2AAgent", "CodexTurnRunner",
    ];

    private static readonly Regex GroupPattern = new(@"^R[1-8](?:\+R[1-8])*$", RegexOptions.CultureInvariant);

    [Test]
    public void Non_codex_runner_code_names_codex_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var codexSources = ReadSources(root, CodexProjectDirectory).ToList();
        var runnerSources = RunnerDirectories.SelectMany(directory => ReadSources(root, directory)).ToList();
        var codexTypes = DeclaredCodexTypes(codexSources);
        NamedCodexTypes.Except(codexTypes).ShouldBeEmpty(
            "a named runner Codex type is no longer declared in the Codex project; the census has lost it");
        DeclaredCodexTypes(runnerSources).ShouldBeEmpty("declare Codex types in " + CodexProjectDirectory);
        runnerSources.Select(source => source.Path).Where(IsCodexFile)
            .ShouldBeEmpty("Codex*.cs, ICodex*.cs and A2A/ files belong in " + CodexProjectDirectory);

        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)), codexTypes);
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        // Arm the census on the Codex project too: it must still name Codex types, or the scan has stopped
        // seeing references.
        HerdrRunnerBoundaryGuardTests.Scan(codexSources, codexTypes).Count.ShouldBeGreaterThan(0,
            "census found no Codex references even in the Codex project; the scan is broken");

        var actual = HerdrRunnerBoundaryGuardTests.Scan(runnerSources, codexTypes);

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Codex through ICodexRunnerBackend instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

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

    [Test]
    public void Runner_codex_files_are_the_codex_named_files_and_the_a2a_folder()
    {
        IsCodexFile("src/Antiphon.SessionRunner/CodexAuthProbe.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner/ICodexRunnerBackend.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner/A2A/RunnerA2ARegistration.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner.Abstractions/CodexThing.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner/SessionRunnerRuntime.cs").ShouldBeFalse();
        IsCodexFile("src/Antiphon.SessionRunner/RunnerCodexThing.cs").ShouldBeFalse();
        IsCodexFile("src/Antiphon.SessionRunner/Nested/A2A.cs").ShouldBeFalse();
    }

    [Test]
    public void Census_declares_codex_types_except_the_ports()
    {
        (string Path, string Source)[] sources =
        [
            ("src/Antiphon.SessionRunner.Codex/CodexAuthProbe.cs",
                "class CodexAuthProbe { } record struct Probe(int A); class CodexOuter { enum CodexInner { A } }"),
            ("src/Antiphon.SessionRunner.Codex/ICodexRunnerBackend.cs", "interface ICodexRunnerBackend { } interface ICodexOther { }"),
            ("src/Antiphon.SessionRunner.Codex/ICodexQuotaProbe.cs", "interface ICodexQuotaProbe { }"),
            ("src/Antiphon.SessionRunner.Codex/ICodexPhoneHomeSettings.cs", "interface ICodexPhoneHomeSettings { }"),
            ("src/Antiphon.SessionRunner.Codex/A2A/CodexTurnRunner.cs", "class CodexTurnRunner { } class RunningTurn { }"),
        ];

        DeclaredCodexTypes(sources).Order(StringComparer.Ordinal).ShouldBe(
            ["CodexAuthProbe", "CodexInner", "CodexOuter", "CodexTurnRunner", "ICodexOther"]);
    }

    [Test]
    public void Allowlist_rejects_duplicates_malformed_rows_unknown_names_and_bad_groups()
    {
        string[] types = ["CodexCliVersionProbe", "CodexAuthProbe"];
        var (_, errors) = ParseAllowlist(
        [
            "# comment",
            "R2 | src/A.cs | CodexCliVersionProbe",
            "R2 | src/A.cs | CodexCliVersionProbe",
            "src/B.cs | CodexCliVersionProbe",
            "R5 | src/C.cs | NotACodexType",
            "R2+R5 | src/D.cs | CodexAuthProbe",
            "lane | src/E.cs | CodexAuthProbe",
            "R9 | src/F.cs | CodexAuthProbe",
        ], types);

        errors.ShouldBe(
        [
            "duplicate-row: src/A.cs | CodexCliVersionProbe",
            "malformed-row: src/B.cs | CodexCliVersionProbe",
            "unknown-name: R5 | src/C.cs | NotACodexType",
            "unknown-group: lane | src/E.cs | CodexAuthProbe",
            "unknown-group: R9 | src/F.cs | CodexAuthProbe",
        ]);
    }

    /// <summary>
    /// A runner-side file that would hold Codex code: <c>Codex*.cs</c>, <c>ICodex*.cs</c>, or anything under the
    /// runner's <c>A2A/</c>.
    /// </summary>
    internal static bool IsCodexFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("ICodex", StringComparison.Ordinal)
            || path.StartsWith("src/Antiphon.SessionRunner/A2A/", StringComparison.Ordinal);
    }

    /// <summary>Codex-prefixed types declared (at any nesting) in the given sources, except the ports.</summary>
    internal static HashSet<string> DeclaredCodexTypes(IEnumerable<(string Path, string Source)> sources)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, source) in sources)
        {
            foreach (var declaration in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                var name = declaration.Identifier.ValueText;
                if ((name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("ICodex", StringComparison.Ordinal))
                    && !Ports.Contains(name))
                    names.Add(name);
            }
        }
        return names;
    }

    private static (HashSet<string> Rows, List<string> Errors) ParseAllowlist(IEnumerable<string> lines, IReadOnlyCollection<string> codexTypes)
    {
        var rows = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var parts = line.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length != 3 || parts.Any(part => part.Length == 0))
            {
                errors.Add("malformed-row: " + line);
                continue;
            }
            if (!GroupPattern.IsMatch(parts[0]))
            {
                errors.Add("unknown-group: " + line);
                continue;
            }
            if (!codexTypes.Contains(parts[2]))
            {
                errors.Add("unknown-name: " + line);
                continue;
            }
            var key = parts[1] + " | " + parts[2];
            if (!rows.Add(key))
                errors.Add("duplicate-row: " + key);
        }
        return (rows, errors);
    }

    private static IEnumerable<(string Path, string Source)> ReadSources(string root, string directory) =>
        Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(file => !file.Path[(directory.Length + 1)..].Split('/').Any(part =>
                part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal) || part.StartsWith('.')))
            .Select(file => (file.Path, File.ReadAllText(file.File)));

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
