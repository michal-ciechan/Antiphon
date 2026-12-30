using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class PlatformSkipGuardTests
{
    // Count each site once in the source project, including files linked into other assemblies.
    // Reduce both ceilings when moving a site to a shared gate. New projects start at zero.
    private const int TotalCeiling = 326;
    private static readonly Dictionary<string, int> Ceilings = new(StringComparer.Ordinal)
    {
        ["Antiphon.Agents.Codex.Tests"] = 7,
        ["Antiphon.Agents.Pty.Tests"] = 43,
        ["Antiphon.Desktop.Tests"] = 7,
        ["Antiphon.E2E"] = 3,
        ["Antiphon.GitInProcess.Tests"] = 1,
        ["Antiphon.Herdr.Tests"] = 6,
        ["Antiphon.LiveClaude.Tests"] = 1,
        ["Antiphon.MarkdownPdf.Tests"] = 1,
        ["Antiphon.OperatorCli.Tests"] = 2,
        ["Antiphon.PtyHost.Tests"] = 26,
        ["Antiphon.Review.Extensions.Scripts.Tests"] = 2,
        ["Antiphon.Server.AgentInstructions.Tests"] = 1,
        ["Antiphon.Server.AgentTui.Tests"] = 3,
        ["Antiphon.Server.ApiKeys.Tests"] = 1,
        ["Antiphon.Server.DesktopLegacyRelease.Tests"] = 6,
        ["Antiphon.Server.DispatchBase.Tests"] = 1,
        ["Antiphon.Server.Git.Tests"] = 31,
        ["Antiphon.Server.Herdr.Tests"] = 3,
        ["Antiphon.Server.InstructionBundles.Tests"] = 2,
        ["Antiphon.Server.LandCleanup.Tests"] = 3,
        ["Antiphon.Server.LandProtocol.Tests"] = 1,
        ["Antiphon.Server.PhoneHome.Tests"] = 2,
        ["Antiphon.Server.PostLandMutation.Tests"] = 2,
        ["Antiphon.Server.RemoteControl.Tests"] = 1,
        ["Antiphon.Server.ReviewEvidence.Tests"] = 1,
        ["Antiphon.Server.Runners.Tests"] = 1,
        ["Antiphon.Server.RunnerSettlement.Tests"] = 4,
        ["Antiphon.Server.SessionQueue.Tests"] = 1,
        ["Antiphon.Server.Sessions.Tests"] = 8,
        ["Antiphon.Server.Settings.Tests"] = 1,
        ["Antiphon.Server.StandingSessions.Tests"] = 1,
        ["Antiphon.Server.WorkspacePaths.Tests"] = 1,
        ["Antiphon.Server.WorktreeCleanup.Tests"] = 7,
        ["Antiphon.ServerStack.Tests"] = 3,
        ["Antiphon.SessionRunner.Tests"] = 25,
        ["Antiphon.TestHarness.Tests"] = 2,
        ["Antiphon.Tests"] = 35,
        ["Antiphon.Tests.Checkpoints.Contracts"] = 34,
        ["Antiphon.Tests.Release"] = 10,
        ["Antiphon.Tests.Scripts"] = 21,
        ["Antiphon.Tests.Support.Scripts"] = 2,
        ["Antiphon.Tests.Tui"] = 13,
    };

    [Test]
    public void Raw_os_skips_must_not_grow()
    {
        var tests = Path.Combine(DockerStackDocuments.RepoRoot, "tests");
        var files = Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin" || part.StartsWith("bin-", StringComparison.Ordinal)))
            .ToArray();
        var texts = CheckoutText.ReadAll(files);
        var sites = new List<(string Project, string Location)>();
        var problems = new List<string>();
        for (var i = 0; i < files.Length; i++)
        {
            var path = Path.GetRelativePath(tests, files[i]).Replace('\\', '/');
            if (path is "Shared/NativeWindowsGate.cs"
                or "Shared/NativeUnixGate.cs"
                or "Antiphon.Tests/TestHelpers/NativeLinuxGate.cs" or "Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs"
                || path == "Shared/Native" + "LinuxOnlyAttribute.cs")
                continue;
            if (texts[i].Contains("[requires:", StringComparison.Ordinal) && !MarkerFixture(path))
                problems.Add($"tests/{path} contains a hand-written [requires: marker. Use NativeWindowsGate.Require(reason) "
                    + "or NativeLinuxGate.Require(reason) for platform-only skips.");
            foreach (var line in RawSites(texts[i]))
                sites.Add((path.Split('/')[0], $"tests/{path}:{line}"));
        }

        var total = Ceilings.Values.Sum();
        if (total > TotalCeiling)
            problems.Add($"Project ceilings total {total} raw OS skips (limit {TotalCeiling}). The total may only fall.");
        if (total < TotalCeiling)
            problems.Add($"Lower the raw OS skip TotalCeiling from {TotalCeiling} to {total}.");
        var byProject = sites.ToLookup(site => site.Project);
        foreach (var project in Ceilings.Keys.Union(byProject.Select(group => group.Key)).Order(StringComparer.Ordinal))
        {
            var group = byProject[project];
            var limit = Ceilings.GetValueOrDefault(project);
            if (group.Count() < limit)
                problems.Add($"Lower the raw OS skip ceiling for {project} from {limit} to {group.Count()}.");
            if (group.Count() <= limit) continue;
            problems.Add($"{project} has {group.Count()} raw OS skips (limit {limit}). Use NativeWindowsGate.Require(reason) "
                + "or NativeLinuxGate.Require(reason).");
            problems.AddRange(group.Select(site => site.Location).Order(StringComparer.Ordinal));
        }
        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems) + Environment.NewLine
            + "For a file move only, lower the old project's ceiling and raise the new project's by the same amount.");
    }

    // These fixtures supply or assert the exact skip text. They still count towards the raw OS skip ceilings.
    private static bool MarkerFixture(string path) => path is
        "Antiphon.Tests.Invariants/PlatformSkipGuardTests.cs"
        or "Antiphon.Tests/Checkpoints/C2446RetainedPackTrxTests.cs"
        or "Antiphon.Tests/Checkpoints/RowRedirectTests.cs"
        or "Antiphon.Tests/Checkpoints/RowRunnerTests.cs"
        or "Antiphon.Tests/Invariants/ExpectedPlatformSkipRosterInvariantTests.cs"
        or "Antiphon.Server.Git.Tests/Invariants/NativeWindowsFixtureGateTests.cs"
        or "Antiphon.ServerStack.Tests/Scripts/C1008PlatformContractTests.cs"
        or "Antiphon.TestHarness.Tests/Scripts/NativeLinuxPolicyExecutionTests.cs"
        or "Antiphon.Tests/Scripts/WindowsUnitPlatformAdmissionTests.cs";

    [Test]
    public void Counts_sites_including_hooks_and_early_returns_but_not_tool_checks_or_comments()
    {
        RawSites("""
            class Example {
                [Before(Test)] void Hook() {
                    if (OperatingSystem.IsWindows()) return;
                    Skip.Test("Windows");
                }
                Example() { if (!IsWindows) throw new TUnit.Core.Exceptions.SkipTestException("ConPTY"); }
                void F() {
                    var linux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
                    Skip.Unless(linux, "Linux");
                }
                void G() { Skip.When(OperatingSystem.IsLinux(), "Windows"); }
                void H() { NativeWindowsGate.Require("Windows"); if (!HaveTool) Skip.Test("missing"); }
                // if (!IsWindows) Skip.Test("Windows");
                void I() { if (!OperatingSystem.IsLinux()) Skip.Test("Linux"); if (!HaveTool) Skip.Test("missing"); }
                [RunOn(OS.Windows)] void J() { }
            }
            """).ShouldBe([4, 6, 9, 11, 14, 15]);
    }

    private static IEnumerable<int> RawSites(string text)
    {
        if (!text.Contains("RunOn", StringComparison.Ordinal) && !text.Contains("Skip", StringComparison.Ordinal))
            yield break;
        var tree = CSharpSyntaxTree.ParseText(text);
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is AttributeSyntax attribute && attribute.Name.GetLastToken().ValueText is "RunOn" or "RunOnAttribute")
            {
                yield return Line(node);
                continue;
            }
            var skip = node switch
            {
                InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } =>
                    call.Expression.GetLastToken().ValueText == "Skip" && call.Name.Identifier.ValueText is "Test" or "When" or "Unless",
                ObjectCreationExpressionSyntax creation => creation.Type.GetLastToken().ValueText == "SkipTestException",
                _ => false,
            };
            if (!skip) continue;
            if (OsGuarded(node))
                yield return Line(node);
        }

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }

    private static bool OsGuarded(SyntaxNode skip)
    {
        static bool OsCheck(SyntaxNode expression) => expression.DescendantTokens().Any(t =>
            t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText is "OperatingSystem" or "OSPlatform" or "IsOSPlatform"
                or "IsWindows" or "IsLinux" or "IsMacOS");

        var member = skip.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        if (member is null) return false;
        var conditions = skip.Ancestors().TakeWhile(a => a != member).OfType<IfStatementSyntax>().Select(i => i.Condition).ToList();
        if (skip is InvocationExpressionSyntax call && call.ArgumentList.Arguments.Count > 1)
            conditions.Add(call.ArgumentList.Arguments[0].Expression);
        // Includes an early return on the supported host, and switches on the host.
        if (conditions.Count == 0) return OsCheck(member);
        if (conditions.Any(OsCheck)) return true;
        return member.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(local =>
            local.Initializer is { } value && OsCheck(value)
            && conditions.Any(c => c.DescendantTokens().Any(t => t.ValueText == local.Identifier.ValueText)));
    }
}
