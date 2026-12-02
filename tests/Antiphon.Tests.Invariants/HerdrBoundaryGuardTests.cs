using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Herdr boundary (owner decision 2026-12-01; docs/herdr-sessions.md "Herdr boundary"): non-Herdr
/// server code reaches Herdr behaviour only through <c>IHerdrLane</c>. Any identifier naming a
/// Herdr server type outside Herdr files, the lane and composition must have a row in
/// <c>herdr-boundary-allowlist.txt</c>; a row whose reference has gone fails too, so the list only
/// shrinks. Comments and strings are not references (syntax tokens only).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HerdrBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/herdr-boundary-allowlist.txt";

    internal static readonly string[] HerdrTypes =
    [
        "HerdrSupervisionStateService", "HerdrSupervisionFailureEvidence", "HerdrAgentKindMap",
        "HerdrLaunchContextResolver", "HerdrPaneDisposalService", "HerdrLabelFollowService",
        "HerdrStatusCorroborationService", "HerdrPlacementLock", "HerdrPendingAlertState",
    ];

    [Test]
    public void Non_herdr_server_code_names_herdr_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)));
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        var actual = Scan(ReadServerSources(root));
        actual.Count.ShouldBeGreaterThan(0, "census found no remaining references; the scan is broken or the list is due to be emptied");

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Herdr through IHerdrLane instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Test]
    public void Scan_reports_a_direct_reference_and_exempts_herdr_files_comments_and_composition()
    {
        (string Path, string Source)[] sources =
        [
            ("server/Application/Services/Widget.cs",
                "class Widget { const string C = HerdrSupervisionStateService.HeldCode; /* HerdrAgentKindMap */ string s = \"HerdrPlacementLock\"; }"),
            ("server/Application/Services/Documented.cs", "/// <see cref=\"HerdrPendingAlertState\"/>\nclass Documented { } // HerdrLabelFollowService"),
            ("server/Application/Services/HerdrSomething.cs", "class HerdrSomething { HerdrAgentKindMap? m; }"),
            ("server/Application/Services/HerdrLane.cs", "class HerdrLane { HerdrSupervisionStateService? s; }"),
            ("server/Composition/AntiphonComposition.cs", "class C { HerdrPaneDisposalService? s; }"),
        ];

        Scan(sources).ShouldBe(["server/Application/Services/Widget.cs | HerdrSupervisionStateService"]);
    }

    [Test]
    public void Allowlist_rejects_duplicates_and_malformed_rows()
    {
        var (_, errors) = ParseAllowlist(
        [
            "# comment",
            "placement | server/A.cs | HerdrPlacementLock",
            "placement | server/A.cs | HerdrPlacementLock",
            "server/B.cs | HerdrPlacementLock",
            "placement | server/C.cs | NotAHerdrType",
        ]);

        errors.ShouldBe(
        [
            "duplicate-row: server/A.cs | HerdrPlacementLock",
            "malformed-row: server/B.cs | HerdrPlacementLock",
            "unknown-type: placement | server/C.cs | NotAHerdrType",
        ]);
    }

    internal static HashSet<string> Scan(IEnumerable<(string Path, string Source)> sources)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if (IsExempt(path) || !HerdrTypes.Any(source.Contains))
                continue;
            foreach (var token in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.IdentifierToken) && HerdrTypes.Contains(token.ValueText, StringComparer.Ordinal))
                    found.Add(path + " | " + token.ValueText);
            }
        }
        return found;
    }

    private static bool IsExempt(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Herdr", StringComparison.Ordinal)
            || name == "IHerdrLane.cs"
            || path.StartsWith("server/Composition/", StringComparison.Ordinal);
    }

    private static (HashSet<string> Rows, List<string> Errors) ParseAllowlist(IEnumerable<string> lines)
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
            if (!HerdrTypes.Contains(parts[2], StringComparer.Ordinal))
            {
                errors.Add("unknown-type: " + line);
                continue;
            }
            var key = parts[1] + " | " + parts[2];
            if (!rows.Add(key))
                errors.Add("duplicate-row: " + key);
        }
        return (rows, errors);
    }

    private static IEnumerable<(string Path, string Source)> ReadServerSources(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "server"), "*.cs", SearchOption.AllDirectories)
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
