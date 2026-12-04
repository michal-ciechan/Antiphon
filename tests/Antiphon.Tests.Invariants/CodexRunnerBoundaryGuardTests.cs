using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Codex boundary in the session runner (owner decision 2026-12-01, Herdr/Codex extraction slice 14;
/// docs/agent-kinds.md §6 "Codex boundary", runner part). Runner code reaches the runner's Codex code only
/// through the port <c>ICodexRunnerBackend</c>. The Codex code is every file in
/// <c>src/Antiphon.SessionRunner</c> named <c>Codex*.cs</c> or <c>ICodex*.cs</c>, plus the <c>A2A/</c> folder
/// (the headless <c>codex exec</c> endpoint, Codex-only; slice 15 moves it whole). A reference is an
/// identifier naming a runner Codex type: every type the runner declares whose name starts with
/// <c>Codex</c> or <c>ICodex</c>, except the port. Codex-named types declared in
/// <c>Antiphon.SessionRunner.Contracts</c> (wire DTOs, problem types) are the wire boundary and not counted.
/// Any reference from a non-Codex runner file must have a row in <c>codex-runner-boundary-allowlist.txt</c>;
/// a row whose reference has gone fails too, so the list only shrinks. A Codex-named type may be declared
/// only in a Codex file. Comments, doc comments, strings and declarations of the same name are not
/// references (the same syntax scan as <see cref="HerdrRunnerBoundaryGuardTests"/>).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CodexRunnerBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/codex-runner-boundary-allowlist.txt";
    private const string RunnerDirectory = "src/Antiphon.SessionRunner";

    /// <summary>The port: runner code may name it.</summary>
    internal static readonly string[] Ports = ["ICodexRunnerBackend"];

    /// <summary>The names the slice-14 brief lists, plus the backend; the declared census must still contain each one.</summary>
    internal static readonly string[] NamedCodexTypes =
    [
        "CodexWindowsLaunchPolicy", "CodexTranscriptTailer", "CodexRolloutProbe", "CodexTranscriptNormalizer",
        "CodexAuthProbe", "CodexCliVersionProbe", "CodexCliVersionRoutes", "CodexCliVersionRefreshService",
        "CodexCliVersionSettings", "CodexLaunchException", "CodexLaunchProblemMapper",
        "CodexSubscriptionUsageProbe", "CodexQuotaProbeSettings", "CodexRunnerBackend", "CodexRunnerComposition",
    ];

    private static readonly Regex GroupPattern = new(@"^R[1-8](?:\+R[1-8])*$", RegexOptions.CultureInvariant);

    [Test]
    public void Non_codex_runner_code_names_codex_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var sources = ReadSources(root, RunnerDirectory).ToList();
        var codexSources = sources.Where(source => IsCodexFile(source.Path)).ToList();
        var otherSources = sources.Where(source => !IsCodexFile(source.Path)).ToList();
        var codexTypes = DeclaredCodexTypes(codexSources);
        NamedCodexTypes.Except(codexTypes).ShouldBeEmpty(
            "a named runner Codex type is no longer declared in a runner Codex file; the census has lost it");
        DeclaredCodexTypes(otherSources).ShouldBeEmpty(
            "declare Codex types in a Codex*.cs file (or A2A/) so slice 15 can move them with the rest");

        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)), codexTypes);
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        // Arm the census on the Codex files too: they must still name Codex types, or the scan has stopped
        // seeing references.
        HerdrRunnerBoundaryGuardTests.Scan(codexSources, codexTypes).Count.ShouldBeGreaterThan(0,
            "census found no Codex references even in the Codex files; the scan is broken");

        var actual = HerdrRunnerBoundaryGuardTests.Scan(otherSources, codexTypes);

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Codex through ICodexRunnerBackend instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Test]
    public void Codex_files_are_the_codex_named_files_and_the_a2a_folder()
    {
        IsCodexFile("src/Antiphon.SessionRunner/CodexAuthProbe.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner/ICodexRunnerBackend.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner/A2A/RunnerA2ARegistration.cs").ShouldBeTrue();
        IsCodexFile("src/Antiphon.SessionRunner/SessionRunnerRuntime.cs").ShouldBeFalse();
        IsCodexFile("src/Antiphon.SessionRunner/RunnerCodexThing.cs").ShouldBeFalse();
        IsCodexFile("src/Antiphon.SessionRunner/Nested/A2A.cs").ShouldBeFalse();
    }

    [Test]
    public void Census_declares_codex_types_except_the_port()
    {
        (string Path, string Source)[] sources =
        [
            ("src/Antiphon.SessionRunner/CodexAuthProbe.cs",
                "class CodexAuthProbe { } record struct Probe(int A); class CodexOuter { enum CodexInner { A } }"),
            ("src/Antiphon.SessionRunner/ICodexRunnerBackend.cs", "interface ICodexRunnerBackend { } interface ICodexOther { }"),
            ("src/Antiphon.SessionRunner/A2A/CodexTurnRunner.cs", "class CodexTurnRunner { } class RunningTurn { }"),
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

    /// <summary>A runner file that holds Codex code: <c>Codex*.cs</c>, <c>ICodex*.cs</c>, or anything under the runner's <c>A2A/</c>.</summary>
    internal static bool IsCodexFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("ICodex", StringComparison.Ordinal)
            || path.StartsWith(RunnerDirectory + "/A2A/", StringComparison.Ordinal);
    }

    /// <summary>Codex-prefixed types declared (at any nesting) in the given sources, except the port.</summary>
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

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
    }
}
