using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Herdr boundary in the session runner (owner decision 2026-12-01, Herdr extraction slice 7;
/// docs/herdr-sessions.md "Herdr boundary in the session runner"): non-Herdr runner code reaches the
/// Herdr pane backend only through <c>IHerdrRunnerBackend</c>. A reference is an identifier naming a
/// runner Herdr type: every type a <c>src/Antiphon.SessionRunner/**/Herdr*.cs</c> file declares whose
/// name starts with <c>Herdr</c> or <c>IHerdr</c> (the client, pane child, sidecars, allocator,
/// placement coordinator, named-tab resolver, launch script and guards, label observer, hosted
/// services, problem mapper, settings, exceptions and the disposal types), except
/// <c>IHerdrRunnerBackend</c> itself. Any reference from a file not named <c>Herdr*.cs</c> (and not
/// <c>IHerdrRunnerBackend.cs</c>) must have a row in <c>herdr-runner-boundary-allowlist.txt</c>; a row
/// whose reference has gone fails too, so the list only shrinks. Comments, doc comments, strings and
/// declarations of the same name are not references (syntax tokens only, a token counts only as a name
/// in an expression or type).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HerdrRunnerBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/herdr-runner-boundary-allowlist.txt";
    private const string RunnerDirectory = "src/Antiphon.SessionRunner";
    private const string BackendInterface = "IHerdrRunnerBackend";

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
        "HerdrRunnerBackend",
    ];

    private static readonly Regex GroupPattern = new(@"^R(?:[1-9]|10)(?:\+R(?:[1-9]|10))*$", RegexOptions.CultureInvariant);

    [Test]
    public void Non_herdr_runner_code_names_herdr_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var sources = ReadRunnerSources(root).ToList();
        var herdrTypes = DeclaredHerdrTypes(sources);
        NamedHerdrTypes.Except(herdrTypes).ShouldBeEmpty(
            "a named runner Herdr type is no longer declared in a Herdr*.cs file; the census has lost it");

        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)), herdrTypes);
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        // Arm the census on the exempt Herdr files too: they must still name Herdr types, or the scan
        // has stopped seeing references.
        Scan(sources, herdrTypes, honourExemptions: false).Count.ShouldBeGreaterThan(0,
            "census found no Herdr references even in the exempt files; the scan is broken");

        var actual = Scan(sources, herdrTypes);

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Herdr through IHerdrRunnerBackend instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Test]
    public void Census_declares_herdr_types_only_from_herdr_files()
    {
        (string Path, string Source)[] sources =
        [
            ("src/Antiphon.SessionRunner/HerdrClient.cs",
                "class HerdrClient { } sealed class HerdrApiException : System.Exception { } record struct PaneBinding(int A); class HerdrClientInner { class HerdrNested { } }"),
            ("src/Antiphon.SessionRunner/IHerdrRunnerBackend.cs", "interface IHerdrRunnerBackend { }"),
            ("src/Antiphon.SessionRunner/HerdrRunnerBackend.cs", "interface IHerdrDisposalBackend { } enum HerdrVerdict { A }"),
            ("src/Antiphon.SessionRunner/Widget.cs", "class HerdrLookalike { }"),
        ];

        DeclaredHerdrTypes(sources).Order(StringComparer.Ordinal).ShouldBe(
            ["HerdrApiException", "HerdrClient", "HerdrClientInner", "HerdrNested", "HerdrVerdict", "IHerdrDisposalBackend"]);
    }

    [Test]
    public void Scan_reports_references_and_exempts_herdr_files_comments_strings_and_declarations()
    {
        string[] types = ["HerdrClient", "HerdrPaneSidecar", "HerdrLastPane", "HerdrLaunchException"];
        (string Path, string Source)[] sources =
        [
            ("src/Antiphon.SessionRunner/Widget.cs",
                "class Widget { HerdrClient? c; /* HerdrPaneSidecar */ string s = \"HerdrLaunchException\"; "
                + "const string HerdrLastPane = \"x\"; void M() { var p = global::Antiphon.SessionRunner.HerdrPaneSidecar.PathFor(\"a\"); } }"),
            ("src/Antiphon.SessionRunner/Documented.cs", "/// <see cref=\"HerdrClient\"/>\nclass Documented { } // HerdrLaunchException"),
            ("src/Antiphon.SessionRunner/Catches.cs", "class C { void M() { try { } catch (HerdrLaunchException) { } } }"),
            ("src/Antiphon.SessionRunner/HerdrSomething.cs", "class HerdrSomething { HerdrClient? c; }"),
            ("src/Antiphon.SessionRunner/IHerdrRunnerBackend.cs", "interface IHerdrRunnerBackend { static object X => new HerdrClient(); }"),
            ("src/Antiphon.SessionRunner/A2A/Nested.cs", "class N { System.Collections.Generic.List<HerdrLastPane> l; }"),
        ];

        Scan(sources, types).Order(StringComparer.Ordinal).ShouldBe(
        [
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

    /// <summary>Herdr-prefixed types declared (at any nesting) in the runner's Herdr*.cs files.</summary>
    internal static HashSet<string> DeclaredHerdrTypes(IEnumerable<(string Path, string Source)> sources)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if (!Path.GetFileName(path).StartsWith("Herdr", StringComparison.Ordinal))
                continue;
            foreach (var declaration in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            {
                var name = declaration.Identifier.ValueText;
                if ((name.StartsWith("Herdr", StringComparison.Ordinal) || name.StartsWith("IHerdr", StringComparison.Ordinal))
                    && name != BackendInterface)
                    names.Add(name);
            }
        }
        return names;
    }

    internal static HashSet<string> Scan(IEnumerable<(string Path, string Source)> sources, IReadOnlyCollection<string> herdrTypes,
        bool honourExemptions = true)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if ((honourExemptions && IsExempt(path)) || !herdrTypes.Any(source.Contains))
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

    private static bool IsExempt(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Herdr", StringComparison.Ordinal) || name == BackendInterface + ".cs";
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

    private static IEnumerable<(string Path, string Source)> ReadRunnerSources(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, RunnerDirectory), "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(file => !file.Path.Split('/').Any(part =>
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
