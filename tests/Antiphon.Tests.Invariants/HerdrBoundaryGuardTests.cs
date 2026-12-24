using System.Text.RegularExpressions;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Herdr boundary (owner decision 2026-12-01; docs/herdr-sessions.md "Herdr boundary"): non-Herdr
/// server code reaches Herdr behaviour only through <c>IHerdrLane</c>. A reference is an identifier
/// naming a Herdr server service type, a Herdr wire/contract type, a Herdr method of
/// <c>ISessionRunnerClient</c>, or a member access <c>RunnerCapabilityFeatures.Herdr*</c>. Any
/// reference outside the exempt files must have a row in <c>herdr-boundary-allowlist.txt</c>; a
/// row whose reference has gone fails too, so the list only shrinks. Comments and strings are not
/// references (syntax tokens only).
/// <para>
/// Exempt files: any file whose name starts with <c>Herdr</c> (the Herdr code itself, including
/// <c>HerdrLane.cs</c>); <c>IHerdrLane.cs</c>; everything under <c>server/Composition/</c>; and the
/// runner wire boundary in <see cref="WireBoundaryFiles"/> plus
/// <c>server/Infrastructure/Agents/SessionRunner/PhoneHome*RunnerClient.cs</c>: the runner-client
/// interface and its implementations, the runner contract mapper and the launch-spec DTO that
/// carries Herdr launch options to the runner.
/// </para>
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HerdrBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/herdr-boundary-allowlist.txt";
    private const string CapabilityFeatures = "RunnerCapabilityFeatures";
    private const string RunnerClientDirectory = "server/Infrastructure/Agents/SessionRunner/";

    internal static readonly string[] HerdrTypes =
    [
        // Herdr server services and policies.
        "HerdrSupervisionStateService", "HerdrSupervisionFailureEvidence", "HerdrAgentKindMap",
        "HerdrLaunchContextResolver", "HerdrPaneDisposalService", "HerdrLabelFollowService",
        "HerdrStatusCorroborationService", "HerdrPlacementLock", "HerdrPendingAlertState",
        // The lane implementation (Antiphon.Server.Herdr since slice 6): non-Herdr code names IHerdrLane;
        // the hand-built constructor fallbacks are the allow-listed exception.
        "HerdrLane",
        // Herdr wire/contract types (Antiphon.SessionRunner.Contracts).
        "HerdrProblemTypes", "HerdrPendingReasons", "HerdrLaunchOptions", "HerdrPaneDisposalCodes",
        "HerdrExitReasons", "HerdrPaneOrigins", "HerdrAttachRequest", "HerdrPaneInspectDto",
        "HerdrNativeSessionSources",
    ];

    /// <summary>The Herdr-only methods of <c>ISessionRunnerClient</c>.</summary>
    internal static readonly string[] HerdrRunnerClientMembers =
    [
        "InspectHerdrPaneAsync", "PreviewHerdrPaneDisposalAsync", "DisposeHerdrPaneAsync",
        "GetHerdrPaneDisposalPreviewAsync", "GetHerdrPaneDisposalAsync", "AttachHerdrAsync",
        "CheckHerdrPlacementAsync",
    ];

    /// <summary>The runner wire boundary: these files ARE the transport to the runner.</summary>
    internal static readonly string[] WireBoundaryFiles =
    [
        "server/Application/Interfaces/ISessionRunnerClient.cs",
        "server/Application/Dtos/AgentLaunchSpec.cs",
        RunnerClientDirectory + "SessionRunnerHttpClient.cs",
        RunnerClientDirectory + "RunnerScopedSessionRunnerClient.cs",
        RunnerClientDirectory + "RoutingSessionRunnerClient.cs",
        RunnerClientDirectory + "RunnerContractMapper.cs",
    ];

    private static readonly Regex CapabilityName = new(@"^RunnerCapabilityFeatures\.Herdr[A-Za-z0-9]+$", RegexOptions.CultureInvariant);

    [Test]
    public void Non_herdr_server_code_names_herdr_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)));
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        var missingExemptions = WireBoundaryFiles.Where(path => !File.Exists(Path.Combine(root, path))).ToList();
        missingExemptions.ShouldBeEmpty("an exempt wire-boundary file has moved; update WireBoundaryFiles and docs/herdr-sessions.md");

        var sources = ReadServerSources(root).ToList();
        // Arm the census on the exempt Herdr files too (the allow-list holds only the lane fallbacks
        // since slice 6): the lane itself must still name Herdr types, or the scan has stopped seeing references.
        Scan(sources, honourExemptions: false).Count.ShouldBeGreaterThan(0,
            "census found no Herdr references even in the exempt files; the scan is broken");

        var actual = Scan(sources);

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
    public void Scan_reports_wire_types_runner_client_methods_and_herdr_capability_flags()
    {
        (string Path, string Source)[] sources =
        [
            ("server/Application/Services/Wire.cs",
                "class Wire { async Task M(ISessionRunnerClient r) { var c = HerdrProblemTypes.Refused; "
                + "await r.InspectHerdrPaneAsync(\"p\", default); var f = RunnerCapabilityFeatures.HerdrAttach; "
                + "var g = RunnerCapabilityFeatures.WorkspaceSlotV1; var h = global::Antiphon.SessionRunner.Contracts.RunnerCapabilityFeatures.HerdrNamedTabPlacement; "
                + "global::Antiphon.SessionRunner.Contracts.HerdrLaunchOptions? o = null; } }"),
            ("server/Application/Services/NotAFlag.cs", "class NotAFlag { string HerdrAttach = Other.HerdrAttach; }"),
            ("server/Application/Interfaces/ISessionRunnerClient.cs", "interface ISessionRunnerClient { Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(); }"),
            ("server/Application/Dtos/AgentLaunchSpec.cs", "record AgentLaunchSpec(HerdrLaunchOptions? Herdr);"),
            ("server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs", "class P { HerdrAttachRequest? r; }"),
            ("server/Infrastructure/Agents/SessionRunner/PendingRunnerSessionInventory.cs", "class Q { string p = HerdrPendingReasons.Unreachable; }"),
        ];

        Scan(sources).Order(StringComparer.Ordinal).ShouldBe(
        [
            "server/Application/Services/Wire.cs | HerdrLaunchOptions",
            "server/Application/Services/Wire.cs | HerdrProblemTypes",
            "server/Application/Services/Wire.cs | InspectHerdrPaneAsync",
            "server/Application/Services/Wire.cs | RunnerCapabilityFeatures.HerdrAttach",
            "server/Application/Services/Wire.cs | RunnerCapabilityFeatures.HerdrNamedTabPlacement",
            "server/Infrastructure/Agents/SessionRunner/PendingRunnerSessionInventory.cs | HerdrPendingReasons",
        ]);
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
            "attach-inspect | server/D.cs | AttachHerdrAsync",
            "backend-flags | server/D.cs | RunnerCapabilityFeatures.HerdrAttach",
            "backend-flags | server/D.cs | RunnerCapabilityFeatures.WorkspaceSlotV1",
        ]);

        errors.ShouldBe(
        [
            "duplicate-row: server/A.cs | HerdrPlacementLock",
            "malformed-row: server/B.cs | HerdrPlacementLock",
            "unknown-name: placement | server/C.cs | NotAHerdrType",
            "unknown-name: backend-flags | server/D.cs | RunnerCapabilityFeatures.WorkspaceSlotV1",
        ]);
    }

    internal static HashSet<string> Scan(IEnumerable<(string Path, string Source)> sources, bool honourExemptions = true)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if ((honourExemptions && IsExempt(path)) || !MayReference(source))
                continue;
            foreach (var token in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens())
            {
                if (!token.IsKind(SyntaxKind.IdentifierToken))
                    continue;
                var name = token.ValueText;
                if (HerdrTypes.Contains(name, StringComparer.Ordinal) || HerdrRunnerClientMembers.Contains(name, StringComparer.Ordinal))
                    found.Add(path + " | " + name);
                else if (name.StartsWith("Herdr", StringComparison.Ordinal) && IsCapabilityFeatureAccess(token))
                    found.Add(path + " | " + CapabilityFeatures + "." + name);
            }
        }
        return found;
    }

    private static bool MayReference(string source) =>
        source.Contains(CapabilityFeatures, StringComparison.Ordinal)
        || HerdrTypes.Any(source.Contains)
        || HerdrRunnerClientMembers.Any(source.Contains);

    /// <summary><c>RunnerCapabilityFeatures.HerdrX</c>, qualified or not.</summary>
    private static bool IsCapabilityFeatureAccess(SyntaxToken token) =>
        token.Parent is IdentifierNameSyntax name
        && name.Parent is MemberAccessExpressionSyntax access
        && access.Name == name
        && access.Expression switch
        {
            IdentifierNameSyntax owner => owner.Identifier.ValueText == CapabilityFeatures,
            MemberAccessExpressionSyntax qualified => qualified.Name.Identifier.ValueText == CapabilityFeatures,
            _ => false,
        };

    private static bool IsExempt(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Herdr", StringComparison.Ordinal)
            || name == "IHerdrLane.cs"
            || path.StartsWith("server/Composition/", StringComparison.Ordinal)
            || WireBoundaryFiles.Contains(path, StringComparer.Ordinal)
            || (path.StartsWith(RunnerClientDirectory, StringComparison.Ordinal)
                && path.IndexOf('/', RunnerClientDirectory.Length) < 0
                && name.StartsWith("PhoneHome", StringComparison.Ordinal)
                && name.EndsWith("RunnerClient.cs", StringComparison.Ordinal));
    }

    private static bool IsKnownName(string name) =>
        HerdrTypes.Contains(name, StringComparer.Ordinal)
        || HerdrRunnerClientMembers.Contains(name, StringComparer.Ordinal)
        || CapabilityName.IsMatch(name);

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
            if (!IsKnownName(parts[2]))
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

    // Read through CheckoutText: the other server guards of the run read the same files, and a cold checkout makes each
    // first open wait for a Defender scan.
    private static IEnumerable<(string Path, string Source)> ReadServerSources(string root)
    {
        var files = Directory.EnumerateFiles(Path.Combine(root, "server"), "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(file => !file.Path.Split('/').Any(part =>
                part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal) || part.StartsWith('.')))
            .ToArray();
        return files.Zip(CheckoutText.ReadAll(files.Select(file => file.File)), (file, source) => (file.Path, source));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
    }
}
