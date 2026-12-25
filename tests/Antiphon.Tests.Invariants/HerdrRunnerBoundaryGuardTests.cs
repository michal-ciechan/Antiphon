using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Herdr boundary in the session runner (owner decision 2026-12-01, Herdr extraction slices 7 and 8;
/// docs/herdr-sessions.md "Herdr boundary in the session runner" and "Herdr project in the session
/// runner"). Since slice 8 the runner's Herdr backend is its own assembly,
/// <c>src/Antiphon.SessionRunner.Herdr</c>, which references <c>src/Antiphon.SessionRunner.Abstractions</c>
/// and never the runner; the runner references both. Runner code (<c>src/Antiphon.SessionRunner</c> and the
/// abstractions) reaches Herdr only through the ports: <c>IHerdrRunnerBackend</c> (what the runner calls),
/// <c>IHerdrRunnerHost</c> and <c>IHerdrRunnerSession</c> (what the backend needs from the runtime and a
/// session, implemented by the runner), and since slice 16 <c>IHerdrRunnerSessionState</c> (a session's
/// backend-owned Herdr state, which the session holds opaquely). A reference is an identifier naming a
/// runner Herdr type: every type the Herdr project declares whose name starts with <c>Herdr</c> or
/// <c>IHerdr</c>, except those four ports. Any reference from runner code must have a row in <c>herdr-runner-boundary-allowlist.txt</c>; a row
/// whose reference has gone fails too, so the list only shrinks. No runner file may be named
/// <c>Herdr*.cs</c> (that exemption ended with the split). Comments, doc comments, strings and declarations
/// of the same name are not references (syntax tokens only, a token counts only as a name in an expression
/// or type).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HerdrRunnerBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/herdr-runner-boundary-allowlist.txt";
    private const string HerdrProjectDirectory = "src/Antiphon.SessionRunner.Herdr";
    private const string HerdrProject = HerdrProjectDirectory + "/Antiphon.SessionRunner.Herdr.csproj";
    private const string AbstractionsProject = "src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj";
    private const string RunnerProject = "src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj";

    /// <summary>The runner code the guard scans: the runner and the abstractions it shares with the backend.</summary>
    private static readonly string[] RunnerDirectories = ["src/Antiphon.SessionRunner", "src/Antiphon.SessionRunner.Abstractions"];

    /// <summary>
    /// The ports: runner code may name these. Slice 16 added <c>IHerdrRunnerSessionState</c>, the session's
    /// opaque handle on its backend-owned Herdr state.
    /// </summary>
    internal static readonly string[] Ports =
        ["IHerdrRunnerBackend", "IHerdrRunnerHost", "IHerdrRunnerSession", "IHerdrRunnerSessionState"];

    /// <summary>The names the slice-7 brief lists; the declared census must still contain each one.</summary>
    internal static readonly string[] NamedHerdrTypes =
    [
        "HerdrClient", "HerdrPaneChild", "HerdrPaneSidecar", "HerdrLastPane", "HerdrPaneAllocator",
        "HerdrNamedTabResolver", "HerdrPlacementCoordinator", "HerdrLaunchScript", "HerdrGkpLaunchGuard",
        "HerdrLabelObserver", "HerdrEventPumpService", "HerdrStatusPushService", "HerdrPeerIdentity",
        "HerdrProblemMapper", "HerdrSettings", "HerdrSnapshotFile",
        "HerdrApiException", "HerdrBackendUnavailableException", "HerdrLaunchException", "HerdrProtocolException",
        "HerdrPaneDisposalService", "HerdrDisposalBackend", "IHerdrDisposalBackend", "HerdrDisposalIdentity",
        "HerdrDisposalLocatorStore", "HerdrDisposalReceiptStore", "HerdrDisposalRedactor",
        "HerdrRunnerBackend", "HerdrSessionState",
    ];

    private static readonly Regex GroupPattern = new(@"^R(?:[1-9]|10)(?:\+R(?:[1-9]|10))*$", RegexOptions.CultureInvariant);

    [Test]
    public void Non_herdr_runner_code_names_herdr_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var herdrSources = ReadSources(root, HerdrProjectDirectory).ToList();
        var runnerSources = RunnerDirectories.SelectMany(directory => ReadSources(root, directory)).ToList();
        var herdrTypes = DeclaredHerdrTypes(herdrSources);
        NamedHerdrTypes.Except(herdrTypes).ShouldBeEmpty(
            "a named runner Herdr type is no longer declared in the Herdr project; the census has lost it");

        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)), herdrTypes);
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        // Arm the census on the Herdr project too: it must still name Herdr types, or the scan has stopped
        // seeing references.
        Scan(herdrSources, herdrTypes).Count.ShouldBeGreaterThan(0,
            "census found no Herdr references even in the Herdr project; the scan is broken");

        runnerSources.Select(source => source.Path).Where(path => Path.GetFileName(path).StartsWith("Herdr", StringComparison.Ordinal))
            .ShouldBeEmpty("Herdr*.cs files belong in " + HerdrProjectDirectory);

        var actual = Scan(runnerSources, herdrTypes);

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Herdr through IHerdrRunnerBackend instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Test]
    public void Herdr_project_and_abstractions_never_reference_the_runner()
    {
        var root = RepoRoot();
        ProjectReferences(root, AbstractionsProject).ShouldNotContain(name =>
            name.StartsWith("Antiphon.SessionRunner", StringComparison.Ordinal) && name != "Antiphon.SessionRunner.Contracts",
            "the abstractions sit below both the runner and its Herdr backend");
        var herdr = ProjectReferences(root, HerdrProject);
        herdr.ShouldNotContain("Antiphon.SessionRunner", "the Herdr backend reaches the runner through IHerdrRunnerHost");
        herdr.ShouldContain("Antiphon.SessionRunner.Abstractions");
        var runner = ProjectReferences(root, RunnerProject);
        runner.ShouldContain("Antiphon.SessionRunner.Herdr");
        runner.ShouldContain("Antiphon.SessionRunner.Abstractions");
    }

    [Test]
    public void Census_declares_herdr_types_except_the_ports()
    {
        (string Path, string Source)[] sources =
        [
            ("src/Antiphon.SessionRunner.Herdr/HerdrClient.cs",
                "class HerdrClient { } sealed class HerdrApiException : System.Exception { } record struct PaneBinding(int A); class HerdrClientInner { class HerdrNested { } }"),
            ("src/Antiphon.SessionRunner.Herdr/IHerdrRunnerBackend.cs", "interface IHerdrRunnerBackend { }"),
            ("src/Antiphon.SessionRunner.Herdr/IHerdrRunnerHost.cs", "interface IHerdrRunnerHost { } interface IHerdrRunnerHost<T> : IHerdrRunnerHost { } record struct LiveHerdrPane(int A);"),
            ("src/Antiphon.SessionRunner.Herdr/IHerdrRunnerSession.cs", "interface IHerdrRunnerSession { }"),
            ("src/Antiphon.SessionRunner.Herdr/HerdrRunnerBackend.cs", "interface IHerdrDisposalBackend { } enum HerdrVerdict { A }"),
            ("src/Antiphon.SessionRunner.Herdr/NativeResumeGuard.cs", "static class NativeResumeGuard { class HerdrInner { } }"),
        ];

        DeclaredHerdrTypes(sources).Order(StringComparer.Ordinal).ShouldBe(
            ["HerdrApiException", "HerdrClient", "HerdrClientInner", "HerdrInner", "HerdrNested", "HerdrVerdict", "IHerdrDisposalBackend"]);
    }

    [Test]
    public void Scan_reports_references_except_comments_strings_declarations_and_ports()
    {
        string[] types = ["HerdrClient", "HerdrPaneSidecar", "HerdrLastPane", "HerdrLaunchException"];
        (string Path, string Source)[] sources =
        [
            ("src/Antiphon.SessionRunner/Widget.cs",
                "class Widget { HerdrClient? c; /* HerdrPaneSidecar */ string s = \"HerdrLaunchException\"; "
                + "const string HerdrLastPane = \"x\"; void M() { var p = global::Antiphon.SessionRunner.HerdrPaneSidecar.PathFor(\"a\"); } }"),
            ("src/Antiphon.SessionRunner/Documented.cs", "/// <see cref=\"HerdrClient\"/>\nclass Documented { } // HerdrLaunchException"),
            ("src/Antiphon.SessionRunner/Catches.cs", "class C { void M() { try { } catch (HerdrLaunchException) { } } }"),
            ("src/Antiphon.SessionRunner/Ports.cs", "class P : IHerdrRunnerHost<P> { IHerdrRunnerBackend b; IHerdrRunnerSession s; }"),
            ("src/Antiphon.SessionRunner.Abstractions/Leak.cs", "class L { HerdrClient? c; }"),
            ("src/Antiphon.SessionRunner/A2A/Nested.cs", "class N { System.Collections.Generic.List<HerdrLastPane> l; }"),
        ];

        Scan(sources, types).Order(StringComparer.Ordinal).ShouldBe(
        [
            "src/Antiphon.SessionRunner.Abstractions/Leak.cs | HerdrClient",
            "src/Antiphon.SessionRunner/A2A/Nested.cs | HerdrLastPane",
            "src/Antiphon.SessionRunner/Catches.cs | HerdrLaunchException",
            "src/Antiphon.SessionRunner/Widget.cs | HerdrClient",
            "src/Antiphon.SessionRunner/Widget.cs | HerdrPaneSidecar",
        ]);
    }

    [Test]
    public void Allowlist_rejects_duplicates_malformed_rows_unknown_names_and_bad_groups()
    {
        string[] types = ["HerdrClient", "HerdrPaneSidecar"];
        var (_, errors) = ParseAllowlist(
        [
            "# comment",
            "R1 | src/A.cs | HerdrClient",
            "R1 | src/A.cs | HerdrClient",
            "src/B.cs | HerdrClient",
            "R2 | src/C.cs | NotAHerdrType",
            "R2+R4 | src/D.cs | HerdrPaneSidecar",
            "lane | src/E.cs | HerdrPaneSidecar",
            "R11 | src/F.cs | HerdrPaneSidecar",
        ], types);

        errors.ShouldBe(
        [
            "duplicate-row: src/A.cs | HerdrClient",
            "malformed-row: src/B.cs | HerdrClient",
            "unknown-name: R2 | src/C.cs | NotAHerdrType",
            "unknown-group: lane | src/E.cs | HerdrPaneSidecar",
            "unknown-group: R11 | src/F.cs | HerdrPaneSidecar",
        ]);
    }

    /// <summary>Herdr-prefixed types declared (at any nesting) in the given Herdr project sources, except the ports.</summary>
    internal static HashSet<string> DeclaredHerdrTypes(IEnumerable<(string Path, string Source)> sources)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, source) in sources)
        {
            foreach (var declaration in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                var name = declaration.Identifier.ValueText;
                if ((name.StartsWith("Herdr", StringComparison.Ordinal) || name.StartsWith("IHerdr", StringComparison.Ordinal))
                    && !Ports.Contains(name))
                    names.Add(name);
            }
        }
        return names;
    }

    internal static HashSet<string> Scan(IEnumerable<(string Path, string Source)> sources, IReadOnlyCollection<string> herdrTypes)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if (!herdrTypes.Any(source.Contains))
                continue;
            foreach (var token in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens())
            {
                // A name used in an expression or a type; a declaration's own identifier is not a reference.
                if (token.IsKind(SyntaxKind.IdentifierToken) && token.Parent is SimpleNameSyntax
                    && herdrTypes.Contains(token.ValueText))
                    found.Add(path + " | " + token.ValueText);
            }
        }
        return found;
    }

    private static (HashSet<string> Rows, List<string> Errors) ParseAllowlist(IEnumerable<string> lines, IReadOnlyCollection<string> herdrTypes)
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
            if (!herdrTypes.Contains(parts[2]))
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
