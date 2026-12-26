using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0110 S7′: every test class is tagged Unit xor Integration so the category-filter fast
/// lane cannot silently rot. A class with neither or both fails this census by name.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class TestLaneCategoryGuardTests
{
    [Test]
    public void every_test_class_is_tagged_unit_xor_integration()
    {
        var testsRoot = Path.Combine(RepoRoot, "tests", typeof(TestLaneCategoryGuardTests).Assembly.GetName().Name!);
        Directory.Exists(testsRoot).ShouldBeTrue("lane-guard-root-exists");
        // CARD-1729 phase 4: the server-free scripts classes moved to their own project keep this census.
        var scriptsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Scripts");
        Directory.Exists(scriptsRoot).ShouldBeTrue("lane-guard-scripts-root-exists");
        // CARD-2082 follow-up: so do the server-free repository invariants.
        var invariantsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Invariants");
        Directory.Exists(invariantsRoot).ShouldBeTrue("lane-guard-invariants-root-exists");
        var assemblyCensusRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.AssemblyCensus");
        Directory.Exists(assemblyCensusRoot).ShouldBeTrue("lane-guard-assembly-census-root-exists");
        // CARD-1729 phase 6: so do the agent TUI and adapter classes carved into Antiphon.Tests.Tui.
        var tuiRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Tests.Tui");
        Directory.Exists(tuiRoot).ShouldBeTrue("lane-guard-tui-root-exists");
        // CARD-1729 phase 7: so do the Git-layer classes carved into Antiphon.Server.Git.Tests.
        var gitRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Git.Tests");
        Directory.Exists(gitRoot).ShouldBeTrue("lane-guard-git-root-exists");
        // Smaller builds step 2: so do the review engine classes carved into Antiphon.Server.Review.Tests.
        var reviewRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Review.Tests");
        Directory.Exists(reviewRoot).ShouldBeTrue("lane-guard-review-root-exists");
        var cleanupRoot = Path.Combine(RepoRoot, "tests", "Antiphon.HostCleanup.Tests");
        Directory.Exists(cleanupRoot).ShouldBeTrue("lane-guard-host-cleanup-root-exists");
        var byoaRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Byoa.Tests");
        var teamHomeRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.TeamHome.Tests");
        var apiSettingsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ApiSettings.Tests");
        var apiKeysRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ApiKeys.Tests");
        var agentTuiRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.AgentTui.Tests");
        var hostingRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Hosting.Tests");
        var phonehomeRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.PhoneHome.Tests");
        var sessionqueueRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.SessionQueue.Tests");
        var reviewwebRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ReviewWeb.Tests");
        var routingRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Routing.Tests");
        var channelsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Channels.Tests");
        var distillationRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Distillation.Tests");
        var quotasRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Quotas.Tests");
        var bootRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Boot.Tests");
        var worktreeCleanupRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.WorktreeCleanup.Tests");
        var heldEventsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.HeldEvents.Tests");
        var workspacePathsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.WorkspacePaths.Tests");
        var receiptScanRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ReceiptScan.Tests");
        var taskProgressRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.TaskProgress.Tests");
        var specialistsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Specialists.Tests");
        var settingsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Settings.Tests");
        var orchestratorRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Orchestrator.Tests");
        var trackerSyncRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.TrackerSync.Tests");
        var capacityRecoveryRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.CapacityRecovery.Tests");
        var dataRetentionRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.DataRetention.Tests");
        var outboundDeliveryRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.OutboundDelivery.Tests");
        var contextCompactionRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.ContextCompaction.Tests");
        var cardsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Cards.Tests");
        var notificationsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Notifications.Tests");
        var agentInstructionsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.AgentInstructions.Tests");
        var workflowsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Workflows.Tests");
        var landDeliveryRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.LandDelivery.Tests");
        var landProtocolRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.LandProtocol.Tests");
        var landCleanupRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.LandCleanup.Tests");
        var projectsRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Projects.Tests");
        var remoteControlRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.RemoteControl.Tests");
        var herdrRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Herdr.Tests");
        var attentionRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.Attention.Tests");
        var runnerCapacityRoot = Path.Combine(RepoRoot, "tests", "Antiphon.Server.RunnerCapacity.Tests");
        Directory.Exists(byoaRoot).ShouldBeTrue("lane-guard-byoa-root-exists");
        Directory.Exists(teamHomeRoot).ShouldBeTrue("lane-guard-teamhome-root-exists");
        Directory.Exists(apiSettingsRoot).ShouldBeTrue("lane-guard-apisettings-root-exists");
        Directory.Exists(apiKeysRoot).ShouldBeTrue("lane-guard-apikeys-root-exists");
        Directory.Exists(agentTuiRoot).ShouldBeTrue("lane-guard-agenttui-root-exists");
        Directory.Exists(hostingRoot).ShouldBeTrue("lane-guard-hosting-root-exists");
        Directory.Exists(phonehomeRoot).ShouldBeTrue("lane-guard-phonehome-root-exists");
        Directory.Exists(sessionqueueRoot).ShouldBeTrue("lane-guard-sessionqueue-root-exists");
        Directory.Exists(reviewwebRoot).ShouldBeTrue("lane-guard-reviewweb-root-exists");
        Directory.Exists(routingRoot).ShouldBeTrue("lane-guard-routing-root-exists");
        Directory.Exists(channelsRoot).ShouldBeTrue("lane-guard-channels-root-exists");
        Directory.Exists(distillationRoot).ShouldBeTrue("lane-guard-distillation-root-exists");
        Directory.Exists(quotasRoot).ShouldBeTrue("lane-guard-quotas-root-exists");
        Directory.Exists(bootRoot).ShouldBeTrue("lane-guard-boot-root-exists");
        Directory.Exists(worktreeCleanupRoot).ShouldBeTrue("lane-guard-worktree-cleanup-root-exists");
        Directory.Exists(heldEventsRoot).ShouldBeTrue("lane-guard-held-events-root-exists");
        Directory.Exists(workspacePathsRoot).ShouldBeTrue("lane-guard-workspace-paths-root-exists");
        Directory.Exists(receiptScanRoot).ShouldBeTrue("lane-guard-receipt-scan-root-exists");
        Directory.Exists(taskProgressRoot).ShouldBeTrue("lane-guard-task-progress-root-exists");
        Directory.Exists(specialistsRoot).ShouldBeTrue("lane-guard-specialists-root-exists");
        Directory.Exists(settingsRoot).ShouldBeTrue("lane-guard-settings-root-exists");
        Directory.Exists(orchestratorRoot).ShouldBeTrue("lane-guard-orchestrator-root-exists");
        Directory.Exists(trackerSyncRoot).ShouldBeTrue("lane-guard-trackersync-root-exists");
        Directory.Exists(capacityRecoveryRoot).ShouldBeTrue("lane-guard-capacityrecovery-root-exists");
        Directory.Exists(dataRetentionRoot).ShouldBeTrue("lane-guard-dataretention-root-exists");
        Directory.Exists(outboundDeliveryRoot).ShouldBeTrue("lane-guard-outbounddelivery-root-exists");
        Directory.Exists(contextCompactionRoot).ShouldBeTrue("lane-guard-contextcompaction-root-exists");
        Directory.Exists(cardsRoot).ShouldBeTrue("lane-guard-cards-root-exists");
        Directory.Exists(notificationsRoot).ShouldBeTrue("lane-guard-notifications-root-exists");
        Directory.Exists(agentInstructionsRoot).ShouldBeTrue("lane-guard-agentinstructions-root-exists");
        Directory.Exists(workflowsRoot).ShouldBeTrue("lane-guard-workflows-root-exists");
        Directory.Exists(landDeliveryRoot).ShouldBeTrue("lane-guard-landdelivery-root-exists");
        Directory.Exists(landProtocolRoot).ShouldBeTrue("lane-guard-landprotocol-root-exists");
        Directory.Exists(landCleanupRoot).ShouldBeTrue("lane-guard-landcleanup-root-exists");
        Directory.Exists(projectsRoot).ShouldBeTrue("lane-guard-projects-root-exists");
        Directory.Exists(remoteControlRoot).ShouldBeTrue("lane-guard-remotecontrol-root-exists");
        Directory.Exists(herdrRoot).ShouldBeTrue("lane-guard-herdr-root-exists");
        Directory.Exists(attentionRoot).ShouldBeTrue("lane-guard-attention-root-exists");
        Directory.Exists(runnerCapacityRoot).ShouldBeTrue("lane-guard-runner-capacity-root-exists");
        var sourceFiles = new[] { testsRoot, scriptsRoot, invariantsRoot, assemblyCensusRoot, tuiRoot, gitRoot, reviewRoot, cleanupRoot, byoaRoot, teamHomeRoot, apiSettingsRoot, apiKeysRoot, agentTuiRoot, hostingRoot, phonehomeRoot, sessionqueueRoot, reviewwebRoot, routingRoot, channelsRoot, distillationRoot, quotasRoot, bootRoot, worktreeCleanupRoot, heldEventsRoot, workspacePathsRoot, receiptScanRoot, taskProgressRoot, specialistsRoot, settingsRoot, orchestratorRoot, trackerSyncRoot, capacityRecoveryRoot, dataRetentionRoot, outboundDeliveryRoot, contextCompactionRoot, cardsRoot, notificationsRoot, agentInstructionsRoot, workflowsRoot, landDeliveryRoot, landProtocolRoot, landCleanupRoot, projectsRoot, remoteControlRoot, herdrRoot, attentionRoot, runnerCapacityRoot }
            .SelectMany(root => CheckoutSnapshot.Files(Path.GetRelativePath(RepoRoot, root), IsBuildOutput))
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !IsBuildOutput(path)).ToArray();
        sourceFiles.ShouldNotBeEmpty("root-has-files");

        AssertLanes(CheckoutSnapshot.ParseAll(sourceFiles).Select(tree => (tree.FilePath, tree)));
    }

    [Test]
    public void source_census_reports_the_real_untagged_class_among_fixture_text()
    {
        const string source = """"
            public class Fixtures
            {
                private const string Raw = """
                    public class RawFixture
                    {
                        [Test]
                        public void Case() { }
                    }
                    """;
                private const string Verbatim = @"
                    public class VerbatimFixture
                    {
                        [Test]
                        public void Case() { }
                    }";
            }
            /*
            public class CommentFixture
            {
                [Test]
                public void Case() { }
            }
            */
            public sealed class UntaggedTests
            {
                public sealed class Fixture { }

                [Test]
                public void Case() { }

                public sealed class NestedTests
                {
                    [Test]
                    public void NestedCase() { }
                }
            }
            """";

        Should.Throw<ShouldAssertException>(() => AssertLanes([("example.cs", CSharpSyntaxTree.ParseText(source))]))
            .Message.ShouldEndWith("untagged test classes: example.cs::UntaggedTests, example.cs::NestedTests");
    }

    private static void AssertLanes(IEnumerable<(string Path, SyntaxTree Tree)> sources)
    {
        var missing = new List<string>();
        var both = new List<string>();
        var methodBoth = new List<string>();

        foreach (var (path, tree) in sources)
        {
            var root = tree.GetRoot();
            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                // Keep the existing census of public class and public sealed class declarations.
                if (!type.Modifiers.Any(SyntaxKind.PublicKeyword)
                    || type.Modifiers.Any(m => m.Kind() is not (SyntaxKind.PublicKeyword or SyntaxKind.SealedKeyword)))
                    continue;

                // Count only this class's own methods and retain the standalone [Test] filter.
                var tests = type.Members.OfType<MethodDeclarationSyntax>()
                    .Where(method => method.AttributeLists.Any(list => list.ToString() == "[Test]"))
                    .ToArray();
                if (tests.Length == 0)
                    continue;

                var classUnit = HasCategory(type, "Unit");
                var classInteg = HasCategory(type, "Integration");
                var id = path + "::" + type.Identifier.ValueText;
                if (!classUnit && !classInteg)
                    missing.Add(id);
                if (classUnit && classInteg)
                    both.Add(id);
                if (classUnit && tests.Any(method => HasCategory(method, "Integration")))
                    methodBoth.Add(id + " (Unit class has an Integration method)");
                if (classInteg && tests.Any(method => HasCategory(method, "Unit")))
                    methodBoth.Add(id + " (Integration class has a Unit method)");
            }
        }

        missing.ShouldBeEmpty("untagged test classes: " + Format(missing));
        both.ShouldBeEmpty("classes tagged both Unit and Integration: " + Format(both));
        methodBoth.ShouldBeEmpty("methods that inherit one lane and declare the other: " + Format(methodBoth));
    }

    private static bool HasCategory(MemberDeclarationSyntax member, string lane) =>
        member.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
            attribute.Name.GetLastToken().ValueText is "Category" or "CategoryAttribute"
            && attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax value
            && value.Token.ValueText == lane);

    private static string Format(IReadOnlyList<string> hits) =>
        hits.Count == 0 ? "(none)" : string.Join(", ", hits);

    private static bool IsBuildOutput(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p =>
            p.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || p.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("bin-", StringComparison.OrdinalIgnoreCase));
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
        }
    }
}
