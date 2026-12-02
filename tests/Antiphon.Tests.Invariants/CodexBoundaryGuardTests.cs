using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// Codex boundary (owner decision 2026-12-01; docs/agent-kinds.md "Codex boundary"): non-Codex
/// server code reaches Codex-specific behaviour only through <c>IAgentKindIntegration</c>. A
/// reference is an identifier naming a Codex-specific server type or static in
/// <see cref="CodexTypes"/>. <c>AgentKind.Codex</c> itself is generic plumbing and is not a
/// reference. Any reference outside the exempt files must have a row in
/// <c>codex-boundary-allowlist.txt</c>; a row whose reference has gone fails too, so the list only
/// shrinks. Comments and strings are not references (syntax tokens only).
/// <para>
/// Exempt files: any file whose name starts with <c>Codex</c> or <c>RunnerCodex</c> (the Codex code
/// itself, including the integrations <c>CodexAgentKindIntegration.cs</c> and
/// <c>CodexRunnerAgentKindIntegration.cs</c>); <c>IAgentKindIntegration.cs</c>; everything under
/// <c>server/Composition/</c>; and the runner wire boundary (the same files as
/// <c>HerdrBoundaryGuardTests.WireBoundaryFiles</c> plus
/// <c>server/Infrastructure/Agents/SessionRunner/PhoneHome*RunnerClient.cs</c>).
/// </para>
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CodexBoundaryGuardTests
{
    private const string AllowlistPath = "tests/Antiphon.Tests.Invariants/codex-boundary-allowlist.txt";
    private const string RunnerClientDirectory = "server/Infrastructure/Agents/SessionRunner/";

    /// <summary>Allow-list groups: A/B are this boundary's covered groups, C-K the later slices.</summary>
    internal static readonly string[] Groups = ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K"];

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
    ];

    [Test]
    public void Non_codex_server_code_names_codex_types_only_from_the_allowlist()
    {
        var root = RepoRoot();
        var (allowed, errors) = ParseAllowlist(File.ReadAllLines(Path.Combine(root, AllowlistPath)));
        errors.ShouldBeEmpty(string.Join(Environment.NewLine, errors));

        var missingExemptions = HerdrBoundaryGuardTests.WireBoundaryFiles
            .Append("server/Application/Interfaces/IAgentKindIntegration.cs")
            .Where(path => !File.Exists(Path.Combine(root, path))).ToList();
        missingExemptions.ShouldBeEmpty("an exempt file has moved; update CodexBoundaryGuardTests and docs/agent-kinds.md");

        var sources = ReadServerSources(root).ToList();
        // Arm the census on the exempt Codex files too: the integration must still name Codex types,
        // or the scan has stopped seeing references.
        Scan(sources, honourExemptions: false).Count.ShouldBeGreaterThan(0,
            "census found no Codex references even in the exempt files; the scan is broken");

        var actual = Scan(sources);

        var unlisted = actual.Except(allowed).Order(StringComparer.Ordinal).ToList();
        unlisted.ShouldBeEmpty("reach Codex through IAgentKindIntegration instead; unlisted references:"
            + Environment.NewLine + string.Join(Environment.NewLine, unlisted));
        var stale = allowed.Except(actual).Order(StringComparer.Ordinal).ToList();
        stale.ShouldBeEmpty("delete the stale allow-list rows:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Test]
    public void Scan_reports_a_direct_reference_and_exempts_codex_files_comments_strings_and_composition()
    {
        (string Path, string Source)[] sources =
        [
            ("server/Application/Services/Widget.cs",
                "class Widget { string a = CodexLaunchArgs.ConfigFlag; /* CodexAccountBootstrap */ string s = \"CodexMcpBoot\"; bool k = kind == AgentKind.Codex; }"),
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
        ]);

        errors.ShouldBe(
        [
            "duplicate-row: server/A.cs | CodexMcpBoot",
            "malformed-row: server/B.cs | CodexMcpBoot",
            "unknown-name: F delivery | server/C.cs | NotACodexType",
            "unknown-group: Z nowhere | server/D.cs | CodexMcpBoot",
            "unknown-group: F | server/E.cs | CodexMcpBoot",
        ]);
    }

    internal static HashSet<string> Scan(IEnumerable<(string Path, string Source)> sources, bool honourExemptions = true)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, source) in sources)
        {
            if ((honourExemptions && IsExempt(path)) || !CodexTypes.Any(source.Contains))
                continue;
            foreach (var token in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.IdentifierToken) && CodexTypes.Contains(token.ValueText, StringComparer.Ordinal))
                    found.Add(path + " | " + token.ValueText);
            }
        }
        return found;
    }

    private static bool IsExempt(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("Codex", StringComparison.Ordinal)
            || name.StartsWith("RunnerCodex", StringComparison.Ordinal)
            || name == "IAgentKindIntegration.cs"
            || path.StartsWith("server/Composition/", StringComparison.Ordinal)
            || HerdrBoundaryGuardTests.WireBoundaryFiles.Contains(path, StringComparer.Ordinal)
            || (path.StartsWith(RunnerClientDirectory, StringComparison.Ordinal)
                && path.IndexOf('/', RunnerClientDirectory.Length) < 0
                && name.StartsWith("PhoneHome", StringComparison.Ordinal)
                && name.EndsWith("RunnerClient.cs", StringComparison.Ordinal));
    }

    /// <summary>Rows are <c>&lt;group letter&gt; &lt;operation&gt; | &lt;path&gt; | &lt;name&gt;</c>.</summary>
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
            if (!CodexTypes.Contains(parts[2], StringComparer.Ordinal))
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
