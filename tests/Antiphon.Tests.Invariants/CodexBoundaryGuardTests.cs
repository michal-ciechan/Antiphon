using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Codex boundary (owner decision 2026-12-01; docs/agent-kinds.md "Codex boundary"): non-Codex
/// server code reaches Codex-specific behaviour only through <c>IAgentKindIntegration</c>. Two
/// kinds of reference are counted, from syntax tokens only (comments and strings never count):
/// <list type="bullet">
/// <item>a type reference: an identifier naming a Codex-specific server type or static in
/// <see cref="CodexTypes"/>, keyed <c>path | Name</c>;</item>
/// <item>a branch: <c>AgentKind.Codex</c> used as a comparison operand (<c>==</c>, <c>!=</c>), a
/// constant pattern (<c>is AgentKind.Codex</c>, <c>or AgentKind.Codex</c>, a switch-expression arm
/// <c>AgentKind.Codex =&gt;</c>, a property pattern) or a <c>case AgentKind.Codex:</c> label, keyed
/// <c>path | AgentKind.Codex@Member</c> by the enclosing member. Naming the value as data (a kind
/// list, an argument, an assignment) is plumbing and is not a branch.</item>
/// </list>
/// Any reference outside the exempt files must have a row in <c>codex-boundary-allowlist.txt</c>;
/// a row whose reference has gone fails too, so the list only shrinks.
/// <para>
/// Exempt files, both kinds: any file whose name starts with <c>Codex</c> or <c>RunnerCodex</c>
/// (the Codex code still under <c>server/</c>, which Server.Codex compiles by link; since slice 13b the
/// integrations and their helpers live in <c>src/Antiphon.Server.Codex</c>, outside the scan, and
/// <see cref="MovedToServerCodex"/> keeps them out of <c>server/</c>); <c>IAgentKindIntegration.cs</c> and the registry
/// <c>AgentKindIntegrations.cs</c>; everything under <c>server/Composition/</c>; and the runner wire
/// boundary (the same files as <c>HerdrBoundaryGuardTests.WireBoundaryFiles</c> plus
/// <c>server/Infrastructure/Agents/SessionRunner/PhoneHome*RunnerClient.cs</c>). Branches only:
/// the pure data and plumbing files in <see cref="BranchExemptFiles"/>, each with its reason.
/// </para>
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CodexBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/codex-boundary-allowlist.txt";
    private const string RunnerClientDirectory = "server/Infrastructure/Agents/SessionRunner/";

    /// <summary>The name column of a branch row starts with this, then the enclosing member.</summary>
    internal const string BranchName = "AgentKind.Codex";

    /// <summary>
    /// Allow-list groups: A/B/C/D/E/F/G/H/I/L are covered by the interface (C model ladder, D
    /// admission/capability policy, E runner sign-in preflight and credential custody, G Herdr
    /// transcript format, L specialist seats and routing); the rest are later slices. J Codex
    /// settings, K workspace.
    /// </summary>
    internal static readonly string[] Groups = ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L"];

    internal static readonly string[] CodexTypes =
    [
        // Launch composition and account bootstrap.
        "CodexLaunchArgs", "CodexAccountBootstrap",
        // CLI-version evidence.
        "CodexCliObservation", "CodexCliProbeDescriptor",
        // Protocol adapters and the submit/startup machinery behind them.
        "RunnerCodexAdapter", "CodexAdapter", "CodexSubmitConfirmation", "CodexSubmitOptions",
        "CodexStartupCaptureStore", "CodexStartupReadiness", "CodexReadyWait", "CodexReadyTracker",
        // Screen detectors (Antiphon.Agents.Pty CodexDetectors.cs) and pointer composer evidence.
        "CodexWorkingIndicator", "CodexMcpBoot", "CodexOutputText", "CodexDoneDetector",
        "CodexTurnScreenTracker", "CodexTrustPromptDetector", "CodexPointerComposerEvidence",
        // Slice 10's moved Codex code: delivery evidence and the usage panel.
        "CodexDeliveryEvidence", "CodexUsagePanel",
        // Slice 11's moved Codex code: the model ladder and its CLI floors.
        "CodexModelLadder",
        // Slice 13b: the integrations themselves and their registration, now in src/Antiphon.Server.Codex.
        // Only the composition root (server/Composition/, exempt) names them.
        "CodexAgentKindIntegration", "CodexRunnerAgentKindIntegration", "CodexAgentKindRegistration",
    ];

    /// <summary>
    /// Slice 13b: the server Codex code that moved to <c>src/Antiphon.Server.Codex</c>, which must not
    /// reappear under <c>server/</c> (a file whose name starts with <c>Codex</c> is exempt from the scan,
    /// so a copy there would otherwise pass).
    /// </summary>
    internal static readonly string[] MovedToServerCodex =
    [
        "server/Application/Core/CodexAgentKindIntegration.cs",
        "server/Application/Core/CodexCliObservation.cs",
        "server/Application/Core/CodexDeliveryEvidence.cs",
        "server/Application/Core/CodexLaunchArgs.cs",
        "server/Application/Core/CodexModelLadder.cs",
        "server/Application/Core/CodexUsagePanel.cs",
        "server/Infrastructure/Agents/Pty/CodexRunnerAgentKindIntegration.cs",
        "server/Infrastructure/Agents/SessionRunner/CodexStartupCaptureStore.cs",
        "server/Infrastructure/Agents/SessionRunner/CodexSubmitConfirmation.cs",
        "server/Infrastructure/Agents/SessionRunner/RunnerCodexAdapter.cs",
    ];

    /// <summary>
    /// The directories Server.Core and Server.Runners compile, and the one Codex file there that
    /// Server.Codex compiles by link (and Server.Runners excludes).
    /// </summary>
    private static readonly string[] CoreAndRunnerDirectories =
    [
        "server/Domain", "server/Application/Interfaces", "server/Application/Dtos", "server/Application/Exceptions",
        "server/Application/Settings", "server/Application/Core",
        "server/Infrastructure/Agents/Pty", "server/Infrastructure/Agents/Tui", "server/Infrastructure/Agents/SessionRunner",
    ];

    private const string LinkedCodexAdapter = "server/Infrastructure/Agents/Pty/CodexAdapter.cs";

    /// <summary>
    /// Files whose <c>AgentKind.Codex</c> branches are pure data or plumbing, not Codex behaviour.
    /// Keep this list short: a file with any behaviour belongs in the allow-list instead.
    /// </summary>
    internal static readonly (string Path, string Reason)[] BranchExemptFiles =
    [
        ("server/Application/Core/ProviderContractCatalog.cs", "catalog data: the per-kind provider contract table"),
        ("server/Application/Core/OrchestratorWorkspaceLayout.cs", "kind-to-CLI enum map for workspace file names"),
        ("server/Application/Services/HerdrAgentKindMap.cs", "kind-to-Herdr-kind enum map at the Herdr boundary"),
        ("server/Application/Services/AgentTuiMetrics.cs", "display: the metric label for a kind"),
        ("server/Application/Services/ProviderCapacityNotice.cs", "display: the provider name in a capacity notice"),
        ("server/Application/Review/ReviewTraceProviders.cs", "catalog data: the kind-to-model-vendor map for trace display"),
    ];

    [Test]
    public void Non_codex_server_code_names_codex_types_and_branches_on_codex_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)));
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        var missingExemptions = HerdrBoundaryGuardTests.WireBoundaryFiles
            .Append("server/Application/Interfaces/IAgentKindIntegration.cs")
            .Append("server/Application/Core/AgentKindIntegrations.cs")
            .Concat(BranchExemptFiles.Select(file => file.Path))
            .Where(path => !File.Exists(Path.Combine(root, path))).ToList();
        missingExemptions.ShouldBeEmpty("an exempt file has moved; update CodexBoundaryGuardTests and docs/agent-kinds.md");

        var sources = ReadServerSources(root).ToList();
        // Arm the census on the exempt files too: the integration must still name Codex types and the
        // catalog must still branch on Codex, or the scan has stopped seeing references.
        var census = Scan(sources, honourExemptions: false);
        census.Count(row => !row.Contains(" | " + BranchName + "@", StringComparison.Ordinal)).ShouldBeGreaterThan(0,
            "census found no Codex type references even in the exempt files; the scan is broken");
        census.Count(row => row.Contains(" | " + BranchName + "@", StringComparison.Ordinal)).ShouldBeGreaterThan(0,
            "census found no AgentKind.Codex branches even in the exempt files; the scan is broken");

        var actual = Scan(sources);

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Codex through IAgentKindIntegration instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Test]
    public void Core_and_runners_hold_no_codex_integration_code_and_reference_no_codex_project()
    {
        var root = RepoRoot();
        var reappeared = MovedToServerCodex.Where(path => File.Exists(Path.Combine(root, path))).ToList();
        reappeared.ShouldBeEmpty("slice 13b moved these to src/Antiphon.Server.Codex; keep them there");
        var missing = MovedToServerCodex
            .Select(path => "src/Antiphon.Server.Codex/" + Path.GetFileName(path))
            .Where(path => !File.Exists(Path.Combine(root, path))).ToList();
        missing.ShouldBeEmpty("the moved Codex integration files are not in src/Antiphon.Server.Codex; update this guard");

        var codexFiles = CoreAndRunnerDirectories
            .SelectMany(directory => Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories))
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Where(path => Path.GetFileName(path) is var name
                && (name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("RunnerCodex", StringComparison.Ordinal)))
            .Where(path => path != LinkedCodexAdapter)
            .Order(StringComparer.Ordinal).ToList();
        codexFiles.ShouldBeEmpty("Codex code belongs in src/Antiphon.Server.Codex, not in the Core or Runners directories");

        foreach (var project in new[] { "src/Antiphon.Server.Core/Antiphon.Server.Core.csproj", "src/Antiphon.Server.Runners/Antiphon.Server.Runners.csproj" })
        {
            var text = File.ReadAllText(Path.Combine(root, project));
            text.ShouldNotContain("Antiphon.Server.Codex.csproj", Case.Sensitive, project + " must not reference the Codex project");
            text.ShouldNotContain("Antiphon.Agents.Pty.Codex.csproj", Case.Sensitive, project + " must not reference the Codex screen detectors");
        }
    }

    [Test]
    public void Scan_reports_a_direct_reference_and_exempts_codex_files_comments_strings_and_composition()
    {
        (string Path, string Source)[] sources =
        [
            ("server/Application/Services/Widget.cs",
                "class Widget { string a = CodexLaunchArgs.ConfigFlag; /* CodexAccountBootstrap */ string s = \"CodexMcpBoot\"; AgentKind k = AgentKind.Codex; }"),
            ("server/Application/Services/Documented.cs", "/// <see cref=\"CodexOutputText\"/>\nclass Documented { } // RunnerCodexAdapter"),
            ("server/Application/Services/CodexSomething.cs", "class CodexSomething { CodexLaunchArgs? m; }"),
            ("server/Infrastructure/Agents/SessionRunner/RunnerCodexAdapter.cs", "class RunnerCodexAdapter { CodexSubmitOptions? o; }"),
            ("server/Application/Services/SessionMessageQueueService.CodexPointers.cs", "partial class Q { bool b = CodexPointerComposerEvidence.IsComplete(); }"),
            ("server/Composition/AntiphonComposition.cs", "class C { CodexAdapter? a; }"),
            ("server/Application/Interfaces/IAgentKindIntegration.cs", "interface I { CodexReadyWait? w; }"),
            ("server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs", "class P { CodexCliObservation? o; }"),
        ];

        Scan(sources).Order(StringComparer.Ordinal).ShouldBe(
        [
            "server/Application/Services/SessionMessageQueueService.CodexPointers.cs | CodexPointerComposerEvidence",
            "server/Application/Services/Widget.cs | CodexLaunchArgs",
        ]);
    }

    [Test]
    public void Scan_reports_codex_branches_by_member_and_ignores_codex_as_data()
    {
        (string Path, string Source)[] sources =
        [
            ("server/Application/Services/Branches.cs",
                """
                class Branches
                {
                    AgentKind[] kinds = [AgentKind.ClaudeCode, AgentKind.Codex];
                    bool Equal(AgentKind k) => k == AgentKind.Codex;
                    bool NotEqual(AgentKind k) => AgentKind.Codex != k;
                    bool Is(AgentKind k) => k is AgentKind.Codex or AgentKind.Grok;
                    bool IsNot(AgentKind k) => k is not (AgentKind.ClaudeCode or AgentKind.Codex);
                    bool IsSimple(AgentKind? k) => k is AgentKind.Codex;
                    bool IsNotSimple(AgentKind? k) => k is not AgentKind.Codex;
                    bool Guarded(AgentKind k, bool b) { switch (k) { case AgentKind.Codex when b: return true; default: return false; } }
                    string Arm(AgentKind k) => k switch { AgentKind.Codex => "c", _ => "" };
                    bool Property(Session s) => s is { Kind: Domain.Enums.AgentKind.Codex };
                    string Case(AgentKind k) { switch (k) { case AgentKind.Codex: return "c"; default: return ""; } }
                    void Data() { Use(AgentKind.Codex); var x = AgentKind.Codex; string s = "k == AgentKind.Codex"; }
                    // if (k == AgentKind.Codex)
                }
                """),
            ("server/Application/Services/CodexBranches.cs", "class C { bool B(AgentKind k) => k == AgentKind.Codex; }"),
            ("server/Application/Core/AgentKindIntegrations.cs", "class R { bool B(AgentKind k) => k == AgentKind.Codex; }"),
            ("server/Application/Core/ProviderContractCatalog.cs", "class P { int F(AgentKind k) => k switch { AgentKind.Codex => 1, _ => 0 }; }"),
        ];

        Scan(sources).Order(StringComparer.Ordinal).ShouldBe(
        [
            "server/Application/Services/Branches.cs | AgentKind.Codex@Arm",
            "server/Application/Services/Branches.cs | AgentKind.Codex@Case",
            "server/Application/Services/Branches.cs | AgentKind.Codex@Equal",
            "server/Application/Services/Branches.cs | AgentKind.Codex@Guarded",
            "server/Application/Services/Branches.cs | AgentKind.Codex@Is",
            "server/Application/Services/Branches.cs | AgentKind.Codex@IsNot",
            "server/Application/Services/Branches.cs | AgentKind.Codex@IsNotSimple",
            "server/Application/Services/Branches.cs | AgentKind.Codex@IsSimple",
            "server/Application/Services/Branches.cs | AgentKind.Codex@NotEqual",
            "server/Application/Services/Branches.cs | AgentKind.Codex@Property",
        ]);
    }

    [Test]
    public void Allowlist_rejects_duplicates_unknown_groups_and_malformed_rows()
    {
        var (_, errors) = ParseAllowlist(
        [
            "# comment",
            "F delivery | server/A.cs | CodexMcpBoot",
            "F delivery | server/A.cs | CodexMcpBoot",
            "server/B.cs | CodexMcpBoot",
            "F delivery | server/C.cs | NotACodexType",
            "Z nowhere | server/D.cs | CodexMcpBoot",
            "F | server/E.cs | CodexMcpBoot",
            "D admission | server/F.cs | AgentKind.Codex@Admit",
            "D admission | server/G.cs | AgentKind.Codex@",
            "D admission | server/H.cs | AgentKind.Codex",
        ]);

        errors.ShouldBe(
        [
            "duplicate-row: server/A.cs | CodexMcpBoot",
            "malformed-row: server/B.cs | CodexMcpBoot",
            "unknown-name: F delivery | server/C.cs | NotACodexType",
            "unknown-group: Z nowhere | server/D.cs | CodexMcpBoot",
            "unknown-group: F | server/E.cs | CodexMcpBoot",
            "unknown-name: D admission | server/G.cs | AgentKind.Codex@",
            "unknown-name: D admission | server/H.cs | AgentKind.Codex",
        ]);
    }

    internal static HashSet<string> Scan(IEnumerable<(string Path, string Source)> sources, bool honourExemptions = true)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if (honourExemptions && IsExempt(path))
                continue;
            var namesTypes = CodexTypes.Any(source.Contains);
            var scansBranches = source.Contains(BranchName, StringComparison.Ordinal)
                && !(honourExemptions && BranchExemptFiles.Any(file => file.Path == path));
            if (!namesTypes && !scansBranches)
                continue;
            var syntaxRoot = CSharpSyntaxTree.ParseText(source).GetRoot();
            if (namesTypes)
            {
                foreach (var token in syntaxRoot.DescendantTokens())
                {
                    if (token.IsKind(SyntaxKind.IdentifierToken) && CodexTypes.Contains(token.ValueText, StringComparer.Ordinal))
                        found.Add(path + " | " + token.ValueText);
                }
            }
            if (scansBranches)
            {
                foreach (var node in syntaxRoot.DescendantNodes())
                {
                    if (IsCodexValue(node) && IsBranch(node))
                        found.Add(path + " | " + BranchName + "@" + EnclosingMember(node));
                }
            }
        }
        return found;
    }

    /// <summary>
    /// <c>AgentKind.Codex</c>, bare or namespace-qualified: a member access in expressions and
    /// constant patterns, a qualified name where the parser reads it as a type (<c>x is AgentKind.Codex</c>).
    /// </summary>
    private static bool IsCodexValue(SyntaxNode node) => node switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText == "Codex" && EndsWithAgentKind(access.Expression),
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText == "Codex" && EndsWithAgentKind(qualified.Left),
        _ => false,
    };

    private static bool EndsWithAgentKind(SyntaxNode node) => node switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText == "AgentKind",
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText == "AgentKind",
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText == "AgentKind",
        _ => false,
    };

    /// <summary>A comparison operand (<c>==</c>, <c>!=</c>, <c>is</c>), a constant or type pattern, or a <c>case</c> label.</summary>
    private static bool IsBranch(SyntaxNode value)
    {
        var node = value;
        while (node.Parent is ParenthesizedExpressionSyntax)
            node = node.Parent;
        return node.Parent switch
        {
            BinaryExpressionSyntax binary => binary.IsKind(SyntaxKind.EqualsExpression)
                || binary.IsKind(SyntaxKind.NotEqualsExpression)
                || binary.IsKind(SyntaxKind.IsExpression),
            ConstantPatternSyntax => true,
            TypePatternSyntax => true,
            CaseSwitchLabelSyntax => true,
            _ => false,
        };
    }

    /// <summary>The enclosing method, property, field, constructor or other member; the type for none.</summary>
    private static string EnclosingMember(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case MethodDeclarationSyntax method: return method.Identifier.ValueText;
                case PropertyDeclarationSyntax property: return property.Identifier.ValueText;
                case ConstructorDeclarationSyntax ctor: return ctor.Identifier.ValueText + ".ctor";
                case FieldDeclarationSyntax field: return field.Declaration.Variables[0].Identifier.ValueText;
                case IndexerDeclarationSyntax: return "this[]";
                case OperatorDeclarationSyntax op: return "operator" + op.OperatorToken.ValueText;
                case ConversionOperatorDeclarationSyntax: return "operator-conversion";
                case EventDeclarationSyntax evt: return evt.Identifier.ValueText;
                case BaseTypeDeclarationSyntax type: return type.Identifier.ValueText;
            }
        }
        return "<global>";
    }

    private static bool IsExempt(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Codex", StringComparison.Ordinal)
            || name.StartsWith("RunnerCodex", StringComparison.Ordinal)
            || name == "IAgentKindIntegration.cs"
            || path == "server/Application/Core/AgentKindIntegrations.cs"
            || path.StartsWith("server/Composition/", StringComparison.Ordinal)
            || HerdrBoundaryGuardTests.WireBoundaryFiles.Contains(path, StringComparer.Ordinal)
            || (path.StartsWith(RunnerClientDirectory, StringComparison.Ordinal)
                && path.IndexOf('/', RunnerClientDirectory.Length) < 0
                && name.StartsWith("PhoneHome", StringComparison.Ordinal)
                && name.EndsWith("RunnerClient.cs", StringComparison.Ordinal));
    }

    /// <summary>
    /// Rows are <c>&lt;group letter&gt; &lt;operation&gt; | &lt;path&gt; | &lt;name&gt;</c>, where the
    /// name is a <see cref="CodexTypes"/> entry or <c>AgentKind.Codex@Member</c>.
    /// </summary>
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
            var tag = parts[0].Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (tag.Length != 2 || !Groups.Contains(tag[0], StringComparer.Ordinal))
            {
                errors.Add("unknown-group: " + line);
                continue;
            }
            var isBranch = parts[2].StartsWith(BranchName + "@", StringComparison.Ordinal)
                && parts[2].Length > BranchName.Length + 1;
            if (!isBranch && !CodexTypes.Contains(parts[2], StringComparer.Ordinal))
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
