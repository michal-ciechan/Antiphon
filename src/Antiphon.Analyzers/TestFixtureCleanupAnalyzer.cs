using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Antiphon.Analyzers;

/// <summary>
/// A test file that builds a Git fixture removes its trees with <c>ReadOnlyDirectory.Delete</c>: Git writes read-only object
/// files, so a raw recursive delete fails on Windows and leaves the fixture behind. ANT1016 reports, in a tests/ file whose
/// text sets up Git (<see cref="GitFixture"/>) and deletes, a <c>Directory.Delete(path, true)</c> or
/// <c>DirectoryInfo.Delete(true)</c> that is not preceded in its block by <c>ReadOnlyDirectory.ClearReadOnly(path)</c> or a loop
/// setting every file under the path to <c>FileAttributes.Normal</c>, beyond the count <see cref="Allowed"/> grants for the
/// file and delete argument. ANT1017 reports a row that grants more deletes than the file still makes, so the list only
/// shrinks. Every test project runs it. Replaces the source scan of TestFixtureCleanupGuardTests, which keeps its name (the
/// merge qualification preflight selects it) and checks that every test project references the analyzers.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestFixtureCleanupAnalyzer : DiagnosticAnalyzer
{
    public const string RawDeleteId = "ANT1016";
    public const string StaleRowId = "ANT1017";

    /// <summary>The text of a file that creates or names a Git fixture.</summary>
    public static readonly Regex GitFixture = new(
        """
        \b(?:git(?:\.exe)?\s+(?:-C\b[^\r\n]*?\s+)?(?:init|clone)\b|Repository\s*\.\s*(?:Init|Initialize|Clone)\s*\(|
        (?:\w*Git\w*|Run|Execute)\s*\([^;{}]{0,200}"(?:init|clone|worktree)(?:"|\s)|
        (?:GitFixture|ScratchGitRepo|GitTreeTemplate|DelegationScratchRepo|LandDeliveryFixture|CompletedCardRunnerFixture|LandingGitFixture)\b)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// A raw recursive delete a Git-fixture file may make: the file, the delete's argument text, how many such deletes and why.
    /// The count keeps a new delete of the same argument from inheriting the row.
    /// </summary>
    public sealed class Row
    {
        public Row(string path, string target, int count, string reason) => (Path, Target, Count, Reason) = (path, target, count, reason);

        public string Path { get; }
        public string Target { get; }
        public int Count { get; }
        public string Reason { get; }
    }

    public static readonly ImmutableArray<Row> Allowed = ImmutableArray.Create<Row>(
        new("tests/Antiphon.E2E/LandDeliveryFixtureProbeTests.cs", "f.Root", 9, "Receipt and mock-verifier probes create evidence folders; Git setup is never called."),
        new("tests/Antiphon.E2E/LandDeliveryFixtureProbeTests.cs", "root", 5, "Receipt and mock-verifier probes create evidence folders; Git setup is never called."),
        new("tests/Antiphon.GitInProcess.Tests/LibGit2VsGitWorktreeListTests.cs", "gone", 1, "Removes a linked checkout to exercise stale registration."),
        new("tests/Antiphon.SessionRunner.Tests/BlockedParkWireTests.cs", "_root", 2, "Runtime and transcript scratch roots. The separately owned Git fixture disposes itself."),
        new("tests/Antiphon.SessionRunner.Tests/C1677RetentionScratch.cs", "m.Path", 1, "Removes a linked checkout to exercise stale registration."),
        new("tests/Antiphon.SessionRunner.Tests/C1677TempSweepNativeTests.cs", "entry + \"/inner\"", 1, "Swaps a scratch child for a link during the cleanup witness."),
        new("tests/Antiphon.SessionRunner.Tests/CompletedCardWorkspaceS5Tests.cs", "stale", 1, "Removes linked checkouts to exercise stale registration."),
        new("tests/Antiphon.SessionRunner.Tests/CompletedCardWorkspaceS5Tests.cs", "absent.Fixture.Checkout", 1, "Removes linked checkouts to exercise stale registration."),
        new("tests/Antiphon.SessionRunner.Tests/CompletedCardWorkspaceS5Tests.cs", "path", 1, "Swaps a build-output directory for a link."),
        new("tests/Antiphon.SessionRunner.Tests/LegacyWorkspaceRemovalGateTests.cs", "path", 1, "Removes a linked checkout to exercise the missing-checkout branch."),
        new("tests/Antiphon.SessionRunner.Tests/LegacyWorkspaceRemovalGateTests.cs", "f.Checkout", 1, "Removes a linked checkout to exercise the missing-checkout branch."),
        new("tests/Antiphon.SessionRunner.Tests/RunnerWorkspaceServiceTests.cs", "root", 1, "Session runtime scratch root."),
        new("tests/Antiphon.SessionRunner.Tests/RunnerWorkspaceServiceTests.cs", "outside", 3, "Outside directories for spill-path containment tests."),
        new("tests/Antiphon.Tests/Agents/RunnerGrokAdapterReadyTestsPty.cs", "root", 1, "Pty scratch root. The separate linked checkout has its own Git removal."),
        new("tests/Antiphon.Tests/Application/AdvisoryChangePolicyTests.Correction.cs", "w.ProducerRoot", 1, "Producer-pack report files. The selection repository has a separate root."),
        new("tests/Antiphon.Tests/Application/AgentTaskDeadSessionReconciliationTests.cs", "projectsRoot", 1, "Project discovery stubs and a plain working directory."),
        new("tests/Antiphon.Tests/Application/AgentTaskDeadSessionReconciliationTests.cs", "cwd", 1, "Project discovery stubs and a plain working directory."),
        new("tests/Antiphon.Tests/Application/AgentTaskDispatchFailureTests.cs", "Path", 1, "Plain workspace for a rejected dispatch."),
        new("tests/Antiphon.Server.LandProtocol.Tests/Application/AgentTaskLandSourceFreshnessRealGitTests.cs", "_root", 1, "Build-slot witness script and invocation marker."),
        new("tests/Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.cs", "h.TempRoot", 1, "Reply harness, attachments and plain workspaces; Git fixtures own separate roots."),
        new("tests/Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.cs", "fileRoot", 1, "Reply harness, attachments and plain workspaces; Git fixtures own separate roots."),
        new("tests/Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.cs", "Path", 1, "Reply harness, attachments and plain workspaces; Git fixtures own separate roots."),
        new("tests/Antiphon.Tests/Application/AgentTaskServiceIntegrationTests.cs", "Path", 1, "Branch for plain workspaces. The declared checkout disposes itself."),
        new("tests/Antiphon.Server.StandingSessions.Tests/Application/AgentTaskStandingAgentDispatchTests.cs", "worktreeRoot", 1, "Empty worktree parent and plain workspace."),
        new("tests/Antiphon.Server.StandingSessions.Tests/Application/AgentTaskStandingAgentDispatchTests.cs", "Path", 1, "Empty worktree parent and plain workspace."),
        new("tests/Antiphon.Tests/Application/AgentTaskWorktreeBaseCreateTests.cs", "temporaryPath", 1, "Plain rejected caller directory or empty provider home."),
        new("tests/Antiphon.Server.TaskParking.Tests/Application/BlockedTaskParkResumeTests.cs", "f.SourcePath", 2, "Removes a linked checkout to exercise parked source disappearance."),
        new("tests/Antiphon.Server.CapacityAdmission.Tests/Application/CapacityAdmissionLifecycleTests.cs", "Path", 1, "Plain workspace for capacity admission."),
        new("tests/Antiphon.Server.CardFiles.Tests/Application/CardTaskFileServiceTests.cs", "world.BoardDir(repo, \"removed-board\")", 1, "Board files and non-repository scratch. Repositories are disposed separately."),
        new("tests/Antiphon.Server.CardFiles.Tests/Application/CardTaskFileServiceTests.cs", "dir", 1, "Board files and non-repository scratch. Repositories are disposed separately."),
        new("tests/Antiphon.Tests.Tui/Application/CodexCliDeliveryWorld.cs", "root", 1, "Harness and run evidence roots; Git is disposed separately."),
        new("tests/Antiphon.Tests.Tui/Application/CodexCliObservationTests.cs", "root", 1, "Session evidence and transcript roots."),
        new("tests/Antiphon.Server.RunnerCapacity.Tests/Application/DefaultRunnerPinTests.cs", "Path", 1, "Plain temporary caller root."),
        new("tests/Antiphon.Server.TaskCommits.Tests/Application/DelegationWorktreeTests.V25.cs", "first.WorktreePath!", 1, "Removes a linked checkout to simulate missing registered path."),
        new("tests/Antiphon.Tests.Release/Application/LandGraphLandRefreshTests.cs", "root", 1, "Synthetic loose-object witness explicitly resets its one read-only file before fallback cleanup."),
        new("tests/Antiphon.Server.LandProtocol.Tests/Application/LandWarmArtifactsTests.cs", "cold.Path", 2, "Cold/warm build artifact directories."),
        new("tests/Antiphon.Server.LandProtocol.Tests/Application/LandWarmArtifactsTests.cs", "path", 1, "Cold/warm build artifact directories."),
        new("tests/Antiphon.Server.Cards.Tests/Application/PlanCatalogServiceTests.cs", "_base", 1, "Synthetic document catalog with no initialized Git repository."),
        new("tests/Antiphon.Server.LandPublication.Tests/Application/RepairSourceSettlementTests.cs", "repair.WorktreePath!", 1, "Removes a linked checkout to simulate missing source."),
        new("tests/Antiphon.Tests/Application/TaskProgressGitTests.cs", "broken", 1, "Invalid repository path used to test failure reporting."),
        new("tests/Antiphon.Tests/Application/TaskProgressPolicyFileArmTests.cs", "broken", 1, "Invalid repository path used to test failure reporting."),
        new("tests/Antiphon.Tests/Application/WorktreeDefaultAdmissionTests.cs", "plain", 2, "Plain directories for the non-repository path."),
        new("tests/Antiphon.Tests/Application/WorktreeDefaultCallerTests.cs", "path", 1, "Plain caller, report and state paths; ScratchGitRepo disposes the actual repositories."),
        new("tests/Antiphon.Server.WorktreeCleanup.Tests/Application/WorktreeRetirementRaceTests.cs", "root", 1, "Synthetic attribute witness explicitly resets its one read-only file before fallback cleanup."),
        new("tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointSourceStateTests.cs", "Path.Combine(repo.Root, \"folder\")", 1, "Ordinary tracked child changed from directory to file as the test stimulus."),
        new("tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/OutputCleanupContractTests.cs", "outside", 1, "Outside sentinel of the junction witness. Repository fixture teardown is separate."),
        new("tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/SafeDeleteTrackedPathDifferentialTests.cs", "Path.Combine(repo, \"a\")", 2, "Ordinary tracked folder deleted as the test stimulus, before and between the two routes. Repository fixture teardown is separate."),
        new("tests/Antiphon.Tests/Checkpoints/OutputCleanupTests.cs", "outside", 1, "Outside sentinels and link-parent holders. Repository fixture teardown is separate."),
        new("tests/Antiphon.Tests/Checkpoints/OutputCleanupTests.cs", "linkRoot", 1, "Outside sentinels and link-parent holders. Repository fixture teardown is separate."),
        new("tests/Antiphon.ServerStack.Tests/Infrastructure/DindRunnerContractTests.cs", "root.FullName", 1, "Claude settings and onboarding scratch directory."),
        new("tests/Antiphon.Server.Git.Tests/Infrastructure/LandWorkspaceTests.cs", "path", 1, "Removes a linked checkout to exercise its recreation."),
        new("tests/Antiphon.Server.WorktreeCleanup.Tests/Infrastructure/WorktreeGuardedCleanupTests.cs", "directory", 2, "Replaces test directories with links during deletion."),
        new("tests/Antiphon.Server.Git.Tests/Infrastructure/WorktreeManagerTests.cs", "first.Path", 1, "Removes linked checkouts or interrupted worktree directories as the stimulus."),
        new("tests/Antiphon.Server.Git.Tests/Infrastructure/WorktreeManagerTests.cs", "missing.Path", 1, "Removes linked checkouts or interrupted worktree directories as the stimulus."),
        new("tests/Antiphon.Server.Git.Tests/Infrastructure/WorktreeManagerTests.cs", "interrupted.Path", 1, "Removes linked checkouts or interrupted worktree directories as the stimulus."),
        new("tests/Antiphon.Server.Git.Tests/Infrastructure/WorktreeManagerTests.cs", "worktree.Path", 1, "Removes linked checkouts or interrupted worktree directories as the stimulus."),
        new("tests/Antiphon.Tests/Scripts/HostJqPrerequisiteScriptTests.cs", "Linked", 1, "Linked checkout lives outside the repository root and has only a Git pointer."),
        new("tests/Antiphon.Tests.Scripts/Scripts/NightlyCoreGoldenTests.cs", "timing", 1, "Timing journal temporary directory."),
        new("tests/Antiphon.Tests.Scripts/Scripts/PostLandEarlyWarningTests.cs", "root", 1, "Process coordination marker directory."),
        new("tests/Antiphon.ServerStack.Tests/Scripts/RemoteScriptContractTests.cs", "directory", 1, "Script staging and diagnostics directories; Git setup is elsewhere."),
        new("tests/Antiphon.ServerStack.Tests/Scripts/RollingVolumeRecycleScriptTests.cs", "root", 1, "Preview and wrapper scratch directories containing coordination state."),
        new("tests/Antiphon.ServerStack.Tests/Scripts/VolumeRetirementContentTests.cs", "root", 7, "Exchange scripts, stubbed audit results and proof files."),
        new("tests/Antiphon.ServerStack.Tests/Scripts/VolumeRetirementHostProofTests.cs", "root", 1, "Shim scratch and synthetic cleanup-ownership witnesses."),
        new("tests/Antiphon.Tests/TestHelpers/LandingFixtureGitInProcessTests.cs", "Path.Combine(gitDir, \"sequencer\")", 1, "Synthetic sequencer marker, removed to allow the next assertion."),
        new("tests/Antiphon.Tests/TestHelpers/OwnedTempLeakTests.cs", "root", 3, "Synthetic scratch and bridge cleanup witnesses without repositories."));

    private static readonly ILookup<string, Row> RowsByPath = Allowed.ToLookup(row => row.Path, StringComparer.Ordinal);

    private static readonly DiagnosticDescriptor RawDelete = new(
        RawDeleteId,
        "Raw recursive delete of a Git fixture tree",
        "{0} deletes {1} recursively; use ReadOnlyDirectory.Delete for Git fixture trees (Git's object files are read-only)",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Git writes read-only object files, so Directory.Delete(path, true) fails on Windows and leaves the fixture " +
            "behind. Use ReadOnlyDirectory.Delete, or clear the attributes first; a delete of a tree Git never touched takes a " +
            "row in TestFixtureCleanupAnalyzer.Allowed with its reason.");

    private static readonly DiagnosticDescriptor StaleRow = new(
        StaleRowId,
        "Stale fixture cleanup row",
        "{0} makes {1} raw recursive delete(s) of {2}; its row in TestFixtureCleanupAnalyzer.Allowed grants {3}: lower the count or delete the row",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(RawDelete, StaleRow);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxTreeAction(Analyze);
    }

    private static void Analyze(SyntaxTreeAnalysisContext context)
    {
        var path = RepositoryPath.UnderTests(context.Tree.FilePath);
        if (path is null) return;
        var rows = RowsByPath[path].ToArray();
        var text = context.Tree.GetText(context.CancellationToken).ToString();
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        if (text.IndexOf("Delete", StringComparison.Ordinal) >= 0)
        {
            // The raw deletes first: the case-insensitive fixture pattern is the costly part, and without a delete the file
            // reports the same (no delete, every row stale) whether or not it is a Git fixture.
            var deletes = context.Tree.GetRoot(context.CancellationToken).DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(call => (Call: call, Target: RawRecursiveDeleteTarget(call)))
                .Where(delete => delete.Target is not null && !ClearsReadOnlyBeforeDelete(delete.Call, delete.Target!))
                .ToList();
            if (deletes.Count == 0 || !GitFixture.IsMatch(text)) deletes.Clear();
            foreach (var (call, found) in deletes)
            {
                var target = found!;
                used.TryGetValue(target, out var count);
                used[target] = count + 1;
                var row = rows.FirstOrDefault(candidate => candidate.Target == target);
                if (row is not null && count < row.Count) continue;
                context.ReportDiagnostic(Diagnostic.Create(RawDelete, call.GetLocation(), path, target));
            }
        }

        foreach (var row in rows)
        {
            used.TryGetValue(row.Target, out var count);
            if (count < row.Count)
                context.ReportDiagnostic(Diagnostic.Create(StaleRow, Location.Create(context.Tree, new TextSpan(0, 0)),
                    path, count, row.Target, row.Count));
        }
    }

    private static string? RawRecursiveDeleteTarget(InvocationExpressionSyntax call)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Delete" } member)
            return null;

        var args = call.ArgumentList.Arguments;
        var receiver = member.Expression.ToString();
        if (receiver == "Directory" || receiver.EndsWith(".Directory", StringComparison.Ordinal))
        {
            if (args.Count != 2)
                return null;
            var recursive = args.SingleOrDefault(arg => arg.NameColon?.Name.Identifier.ValueText == "recursive") ?? args[1];
            var path = args[0] == recursive ? args[1] : args[0];
            return recursive.Expression.IsKind(SyntaxKind.TrueLiteralExpression) ? path.Expression.ToString() : null;
        }

        // DirectoryInfo.Delete has a single recursive argument.
        return args.Count == 1 && args[0].Expression.IsKind(SyntaxKind.TrueLiteralExpression)
            ? receiver : null;
    }

    private static bool ClearsReadOnlyBeforeDelete(InvocationExpressionSyntax delete, string target)
    {
        if (delete.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax block } statement)
            return false;

        foreach (var previous in block.Statements.TakeWhile(node => node.SpanStart < statement.SpanStart))
        {
            if (previous is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax clear }
                && clear.Expression.ToString() == "ReadOnlyDirectory.ClearReadOnly"
                && clear.ArgumentList.Arguments.Count == 1
                && clear.ArgumentList.Arguments[0].Expression.ToString() == target)
                return true;

            if (previous is not ForEachStatementSyntax { Expression: InvocationExpressionSyntax enumerate } loop)
                continue;

            // Some fixtures already normalize every file under the exact root before deleting it.
            var args = enumerate.ArgumentList.Arguments;
            var body = loop.Statement is BlockSyntax { Statements.Count: 1 } braces ? braces.Statements[0] : loop.Statement;
            if (enumerate.Expression.ToString() is "Directory.EnumerateFiles" or "System.IO.Directory.EnumerateFiles"
                && args.Count == 3
                && args[0].Expression.ToString() == target
                && args[1].Expression is LiteralExpressionSyntax pattern && pattern.Token.ValueText == "*"
                && args[2].Expression.ToString() == "SearchOption.AllDirectories"
                && body is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax set }
                && set.Expression.ToString() == "File.SetAttributes"
                && set.ArgumentList.Arguments.Count == 2
                && set.ArgumentList.Arguments[0].Expression.ToString() == loop.Identifier.ValueText
                && set.ArgumentList.Arguments[1].Expression.ToString() == "FileAttributes.Normal")
                return true;
        }

        return false;
    }
}
