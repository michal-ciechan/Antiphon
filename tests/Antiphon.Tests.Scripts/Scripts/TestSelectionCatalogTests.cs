using System.Collections;
using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1313: the shipped policy and selection catalog (project universe, live and other-OS obligations, mixed fake and
/// real delivery), in-process (moved from scripts/test-test-selection.ps1 by the 2026-11-22 plan, unit 3).
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class TestSelectionCatalogTests
{
    private static string Repo => DelegateScriptRunner.RepoRoot;

    private static IDictionary Catalog(PolicyFile policy) =>
        TestSelectionCatalog.Read(Path.Combine(Repo, "tests", "test-selection-policy.json"), policy.Object.SelectionCatalog.Hash);

    private static IDictionary Set(IDictionary catalog, string id) => C1313.Dicts(catalog["sets"]).Single(set => set["id"] as string == id);

    [Test]
    public void C1313_ProjectAndCatalogUniverse()
    {
        var policy = NightlyPolicy.Read(Repo, "");
        var census = NightlyPolicy.TestProjectUniverse(Repo, policy.Object);
        census.Ok.ShouldBeTrue("C1313 project-universe: missing=" + string.Join(",", census.Missing) + " extra=" + string.Join(",", census.Extra));
        var roles = policy.Object.ProjectDispositions;
        // A probe's consumers are exactly the test projects that reference it. No project references the capture probe: it is
        // built and run by hand (nightly-probe-capture), and NightlyExecutionDiagnosticTests reads its committed captures.
        const string timingProbe = "tests/Antiphon.TestTiming.Probe/Antiphon.TestTiming.Probe.csproj";
        const string captureProbe = "scripts/fixtures/nightly/c1375-probe/Probe.csproj";
        string[] Referencing(string probe) => census.Disk.Where(project => XDocument.Load(Path.Combine(Repo, project)).Descendants("ProjectReference")
            .Any(r => Path.GetFullPath(Path.Combine(Repo, Path.GetDirectoryName(project)!, ((string?)r.Attribute("Include") ?? "").Replace('\\', '/')))
                == Path.GetFullPath(Path.Combine(Repo, probe)))).Order(StringComparer.Ordinal).ToArray();
        Referencing(captureProbe).ShouldBeEmpty("C1313 capture-probe-reference: name its consumers by reference, as for the timing probe");
        var ownedProbes = roles.Where(r => r.Project is timingProbe or captureProbe && r.Role == "child" && !string.IsNullOrEmpty(r.Reason)).ToList();
        foreach (var probe in ownedProbes)
        {
            string[] expected = probe.Project == timingProbe ? Referencing(timingProbe) : ["tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj"];
            string[] stated = [.. (probe.Consumers ?? []).Order(StringComparer.Ordinal)];
            stated.ShouldBe(expected, "C1313 probe-consumers " + probe.Project);
        }
        var extraSuites = new[]
        {
            (Suite: "observability", Project: "tests/Antiphon.Observability.Tests/Antiphon.Observability.Tests.csproj"),
            (Suite: "migrations", Project: "tests/Antiphon.Migrations.Tests/Antiphon.Migrations.Tests.csproj"),
            (Suite: "checkpoints", Project: "tests/Antiphon.Tests.Checkpoints/Antiphon.Tests.Checkpoints.csproj"),
            (Suite: "server-core", Project: "tests/Antiphon.Server.Core.Tests/Antiphon.Server.Core.Tests.csproj"),
            (Suite: "server-persistence", Project: "tests/Antiphon.Server.Persistence.Tests/Antiphon.Server.Persistence.Tests.csproj"),
            (Suite: "server-integrations", Project: "tests/Antiphon.Server.Integrations.Tests/Antiphon.Server.Integrations.Tests.csproj"),
            (Suite: "server-runners", Project: "tests/Antiphon.Server.Runners.Tests/Antiphon.Server.Runners.Tests.csproj"),
            (Suite: "tui", Project: "tests/Antiphon.Tests.Tui/Antiphon.Tests.Tui.csproj"),
            (Suite: "antiphon-scripts", Project: "tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj"),
            (Suite: "antiphon-release", Project: "tests/Antiphon.Tests.Release/Antiphon.Tests.Release.csproj"),
            (Suite: "invariants", Project: "tests/Antiphon.Tests.Invariants/Antiphon.Tests.Invariants.csproj"),
            (Suite: "assembly-census", Project: "tests/Antiphon.Tests.AssemblyCensus/Antiphon.Tests.AssemblyCensus.csproj"),
            (Suite: "review-artifacts-s3", Project: "tests/Antiphon.Review.Artifacts.S3.Tests/Antiphon.Review.Artifacts.S3.Tests.csproj"),
            (Suite: "review-events-messagepack", Project: "tests/Antiphon.Review.Events.MessagePack.Tests/Antiphon.Review.Events.MessagePack.Tests.csproj"),
            (Suite: "review-extensions-mcp", Project: "tests/Antiphon.Review.Extensions.Mcp.Tests/Antiphon.Review.Extensions.Mcp.Tests.csproj"),
            (Suite: "review-extensions-scripts", Project: "tests/Antiphon.Review.Extensions.Scripts.Tests/Antiphon.Review.Extensions.Scripts.Tests.csproj"),
            (Suite: "review-splitters-tree-sitter", Project: "tests/Antiphon.Review.Splitters.TreeSitter.Tests/Antiphon.Review.Splitters.TreeSitter.Tests.csproj"),
            (Suite: "server-review", Project: "tests/Antiphon.Server.Review.Tests/Antiphon.Server.Review.Tests.csproj"),
            (Suite: "host-cleanup", Project: "tests/Antiphon.HostCleanup.Tests/Antiphon.HostCleanup.Tests.csproj"),
            (Suite: "server-byoa", Project: "tests/Antiphon.Server.Byoa.Tests/Antiphon.Server.Byoa.Tests.csproj"),
            (Suite: "server-teamhome", Project: "tests/Antiphon.Server.TeamHome.Tests/Antiphon.Server.TeamHome.Tests.csproj"),
            (Suite: "server-apisettings", Project: "tests/Antiphon.Server.ApiSettings.Tests/Antiphon.Server.ApiSettings.Tests.csproj"),
            (Suite: "server-apikeys", Project: "tests/Antiphon.Server.ApiKeys.Tests/Antiphon.Server.ApiKeys.Tests.csproj"),
            (Suite: "server-agenttui", Project: "tests/Antiphon.Server.AgentTui.Tests/Antiphon.Server.AgentTui.Tests.csproj"),
            (Suite: "server-hosting", Project: "tests/Antiphon.Server.Hosting.Tests/Antiphon.Server.Hosting.Tests.csproj"),
            (Suite: "server-phonehome", Project: "tests/Antiphon.Server.PhoneHome.Tests/Antiphon.Server.PhoneHome.Tests.csproj"),
            (Suite: "server-sessionqueue", Project: "tests/Antiphon.Server.SessionQueue.Tests/Antiphon.Server.SessionQueue.Tests.csproj"),
            (Suite: "server-reviewweb", Project: "tests/Antiphon.Server.ReviewWeb.Tests/Antiphon.Server.ReviewWeb.Tests.csproj"),
            (Suite: "server-routing", Project: "tests/Antiphon.Server.Routing.Tests/Antiphon.Server.Routing.Tests.csproj"),
            (Suite: "server-channels", Project: "tests/Antiphon.Server.Channels.Tests/Antiphon.Server.Channels.Tests.csproj"),
            (Suite: "server-distillation", Project: "tests/Antiphon.Server.Distillation.Tests/Antiphon.Server.Distillation.Tests.csproj"),
            (Suite: "server-quotas", Project: "tests/Antiphon.Server.Quotas.Tests/Antiphon.Server.Quotas.Tests.csproj"),
            (Suite: "server-boot", Project: "tests/Antiphon.Server.Boot.Tests/Antiphon.Server.Boot.Tests.csproj"),
            (Suite: "server-worktree-cleanup", Project: "tests/Antiphon.Server.WorktreeCleanup.Tests/Antiphon.Server.WorktreeCleanup.Tests.csproj"),
            (Suite: "server-held-events", Project: "tests/Antiphon.Server.HeldEvents.Tests/Antiphon.Server.HeldEvents.Tests.csproj"),
            (Suite: "server-workspace-paths", Project: "tests/Antiphon.Server.WorkspacePaths.Tests/Antiphon.Server.WorkspacePaths.Tests.csproj"),
            (Suite: "server-receipt-scan", Project: "tests/Antiphon.Server.ReceiptScan.Tests/Antiphon.Server.ReceiptScan.Tests.csproj"),
            (Suite: "server-task-progress", Project: "tests/Antiphon.Server.TaskProgress.Tests/Antiphon.Server.TaskProgress.Tests.csproj"),
            (Suite: "server-specialists", Project: "tests/Antiphon.Server.Specialists.Tests/Antiphon.Server.Specialists.Tests.csproj"),
            (Suite: "server-settings", Project: "tests/Antiphon.Server.Settings.Tests/Antiphon.Server.Settings.Tests.csproj"),
            (Suite: "server-orchestrator", Project: "tests/Antiphon.Server.Orchestrator.Tests/Antiphon.Server.Orchestrator.Tests.csproj"),
            (Suite: "server-trackersync", Project: "tests/Antiphon.Server.TrackerSync.Tests/Antiphon.Server.TrackerSync.Tests.csproj"),
            (Suite: "server-capacityrecovery", Project: "tests/Antiphon.Server.CapacityRecovery.Tests/Antiphon.Server.CapacityRecovery.Tests.csproj"),
            (Suite: "server-dataretention", Project: "tests/Antiphon.Server.DataRetention.Tests/Antiphon.Server.DataRetention.Tests.csproj"),
            (Suite: "server-outbounddelivery", Project: "tests/Antiphon.Server.OutboundDelivery.Tests/Antiphon.Server.OutboundDelivery.Tests.csproj"),
            (Suite: "server-contextcompaction", Project: "tests/Antiphon.Server.ContextCompaction.Tests/Antiphon.Server.ContextCompaction.Tests.csproj"),
            (Suite: "server-cards", Project: "tests/Antiphon.Server.Cards.Tests/Antiphon.Server.Cards.Tests.csproj"),
            (Suite: "server-notifications", Project: "tests/Antiphon.Server.Notifications.Tests/Antiphon.Server.Notifications.Tests.csproj"),
            (Suite: "server-agentinstructions", Project: "tests/Antiphon.Server.AgentInstructions.Tests/Antiphon.Server.AgentInstructions.Tests.csproj"),
            (Suite: "server-workflows", Project: "tests/Antiphon.Server.Workflows.Tests/Antiphon.Server.Workflows.Tests.csproj"),
            (Suite: "server-landdelivery", Project: "tests/Antiphon.Server.LandDelivery.Tests/Antiphon.Server.LandDelivery.Tests.csproj"),
            (Suite: "server-landprotocol", Project: "tests/Antiphon.Server.LandProtocol.Tests/Antiphon.Server.LandProtocol.Tests.csproj"),
            (Suite: "server-landpublication", Project: "tests/Antiphon.Server.LandPublication.Tests/Antiphon.Server.LandPublication.Tests.csproj"),
            (Suite: "server-landcleanup", Project: "tests/Antiphon.Server.LandCleanup.Tests/Antiphon.Server.LandCleanup.Tests.csproj"),
            (Suite: "server-projects", Project: "tests/Antiphon.Server.Projects.Tests/Antiphon.Server.Projects.Tests.csproj"),
            (Suite: "server-remotecontrol", Project: "tests/Antiphon.Server.RemoteControl.Tests/Antiphon.Server.RemoteControl.Tests.csproj"),
            (Suite: "server-herdr", Project: "tests/Antiphon.Server.Herdr.Tests/Antiphon.Server.Herdr.Tests.csproj"),
            (Suite: "server-attention", Project: "tests/Antiphon.Server.Attention.Tests/Antiphon.Server.Attention.Tests.csproj"),
            (Suite: "server-runner-capacity", Project: "tests/Antiphon.Server.RunnerCapacity.Tests/Antiphon.Server.RunnerCapacity.Tests.csproj"),
            (Suite: "server-host-load", Project: "tests/Antiphon.Server.HostLoad.Tests/Antiphon.Server.HostLoad.Tests.csproj"),
            (Suite: "server-supervision", Project: "tests/Antiphon.Server.Supervision.Tests/Antiphon.Server.Supervision.Tests.csproj"),
            (Suite: "server-dispatch-concurrency", Project: "tests/Antiphon.Server.DispatchConcurrency.Tests/Antiphon.Server.DispatchConcurrency.Tests.csproj"),
            (Suite: "server-card-files", Project: "tests/Antiphon.Server.CardFiles.Tests/Antiphon.Server.CardFiles.Tests.csproj"),
            (Suite: "server-expectations", Project: "tests/Antiphon.Server.Expectations.Tests/Antiphon.Server.Expectations.Tests.csproj"),
            (Suite: "server-post-land-mutation", Project: "tests/Antiphon.Server.PostLandMutation.Tests/Antiphon.Server.PostLandMutation.Tests.csproj"),
            (Suite: "server-standing-sessions", Project: "tests/Antiphon.Server.StandingSessions.Tests/Antiphon.Server.StandingSessions.Tests.csproj"),
            (Suite: "server-task-parking", Project: "tests/Antiphon.Server.TaskParking.Tests/Antiphon.Server.TaskParking.Tests.csproj"),
            (Suite: "server-task-create", Project: "tests/Antiphon.Server.TaskCreate.Tests/Antiphon.Server.TaskCreate.Tests.csproj"),
            (Suite: "server-task-reply", Project: "tests/Antiphon.Server.TaskReply.Tests/Antiphon.Server.TaskReply.Tests.csproj"),
            (Suite: "server-stack-contracts", Project: "tests/Antiphon.Server.StackContracts.Tests/Antiphon.Server.StackContracts.Tests.csproj"),
            (Suite: "server-dispatch-pipeline", Project: "tests/Antiphon.Server.DispatchPipeline.Tests/Antiphon.Server.DispatchPipeline.Tests.csproj"),
            (Suite: "server-dispatch-base", Project: "tests/Antiphon.Server.DispatchBase.Tests/Antiphon.Server.DispatchBase.Tests.csproj"),
            (Suite: "server-review-evidence", Project: "tests/Antiphon.Server.ReviewEvidence.Tests/Antiphon.Server.ReviewEvidence.Tests.csproj"),
            (Suite: "server-sessions", Project: "tests/Antiphon.Server.Sessions.Tests/Antiphon.Server.Sessions.Tests.csproj"),
            (Suite: "server-runner-settlement", Project: "tests/Antiphon.Server.RunnerSettlement.Tests/Antiphon.Server.RunnerSettlement.Tests.csproj"),
            (Suite: "server-task-commits", Project: "tests/Antiphon.Server.TaskCommits.Tests/Antiphon.Server.TaskCommits.Tests.csproj"),
            (Suite: "server-instruction-bundles", Project: "tests/Antiphon.Server.InstructionBundles.Tests/Antiphon.Server.InstructionBundles.Tests.csproj"),
            (Suite: "server-capacity-admission", Project: "tests/Antiphon.Server.CapacityAdmission.Tests/Antiphon.Server.CapacityAdmission.Tests.csproj"),
            (Suite: "server-boot-watch", Project: "tests/Antiphon.Server.BootWatch.Tests/Antiphon.Server.BootWatch.Tests.csproj"),
            (Suite: "server-task-checks", Project: "tests/Antiphon.Server.TaskChecks.Tests/Antiphon.Server.TaskChecks.Tests.csproj"),
            (Suite: "analyzers", Project: "tests/Antiphon.Analyzers.Tests/Antiphon.Analyzers.Tests.csproj"),
            (Suite: "test-harness", Project: "tests/Antiphon.TestHarness.Tests/Antiphon.TestHarness.Tests.csproj"),
            (Suite: "server-desktop-legacy-release", Project: "tests/Antiphon.Server.DesktopLegacyRelease.Tests/Antiphon.Server.DesktopLegacyRelease.Tests.csproj"),
            (Suite: "operator-cli", Project: "tests/Antiphon.OperatorCli.Tests/Antiphon.OperatorCli.Tests.csproj"),
            (Suite: "desktop", Project: "tests/Antiphon.Desktop.Tests/Antiphon.Desktop.Tests.csproj"),
            (Suite: "server-stack", Project: "tests/Antiphon.ServerStack.Tests/Antiphon.ServerStack.Tests.csproj"),
        }.Where(entry => File.Exists(Path.Combine(Repo, entry.Project))).ToArray();
        var rc = policy.Object.Profiles["rc"].RequiredSuites;
        var nightly = policy.Object.Profiles["nightly"].RequiredSuites;
        var assembliesOwned = extraSuites.All(entry => rc.Contains(entry.Suite) && nightly.Contains(entry.Suite)
            && roles.Count(r => r.Project == entry.Project && r.Role == "primary"
                && !string.IsNullOrEmpty(r.Reason) && r.Consumers is { Length: 0 }) == 1);
        var authority = ReleaseAuthority.PolicyFromBytes(File.ReadAllBytes(Path.Combine(Repo, "tests", "test-execution-policy.json")));
        var extra = extraSuites.Length;
        // Herdr/Codex extraction slices 1 and 2: the opt-in Herdr and Codex assemblies are primary projects whose suites
        // are manual and are required by no profile and no default selection (owner decision 2026-12-01).
        var optInSuites = new[]
        {
            (Suite: "herdr", Project: "tests/Antiphon.Herdr.Tests/Antiphon.Herdr.Tests.csproj"),
            (Suite: "codex", Project: "tests/Antiphon.Agents.Codex.Tests/Antiphon.Agents.Codex.Tests.csproj"),
        }.Where(entry => File.Exists(Path.Combine(Repo, entry.Project))).ToArray();
        var optIn = optInSuites.Length;
        foreach (var (suiteId, project) in optInSuites)
        {
            policy.Object.Suites.TryGetValue(suiteId, out var suite).ShouldBeTrue("C1313 " + suiteId + "-suite");
            (string.Equals(suite!.Mode, "manual", StringComparison.Ordinal) && suite.Project == project
                && !rc.Contains(suiteId) && !nightly.Contains(suiteId) && !(policy.Object.DefaultSuites ?? []).Contains(suiteId)
                && !authority.RequiredSuites.Contains(suiteId)
                && roles.Count(r => r.Project == project && r.Role == "primary" && r.Consumers is { Length: 0 }) == 1)
                .ShouldBeTrue("C1313 " + suiteId + "-opt-in");
        }
        // Group-110 round 16: the checkpoint contracts assembly (real git, real builds) is a primary project whose suite rc
        // Full requires and the master nightly profile and default selection leave out; Merge and rc Impact select it by change.
        var rcOnlySuites = new[]
        {
            (Suite: "checkpoint-contracts", Project: "tests/Antiphon.Tests.Checkpoints.Contracts/Antiphon.Tests.Checkpoints.Contracts.csproj"),
        }.Where(entry => File.Exists(Path.Combine(Repo, entry.Project))).ToArray();
        var rcOnly = rcOnlySuites.Length;
        foreach (var (suiteId, project) in rcOnlySuites)
        {
            policy.Object.Suites.TryGetValue(suiteId, out var suite).ShouldBeTrue("C1313 " + suiteId + "-suite");
            (string.Equals(suite!.Mode, "unattended", StringComparison.Ordinal) && suite.Project == project
                && rc.Contains(suiteId) && !nightly.Contains(suiteId) && !(policy.Object.DefaultSuites ?? []).Contains(suiteId)
                && authority.RequiredSuites.Contains(suiteId)
                && roles.Count(r => r.Project == project && r.Role == "primary" && !string.IsNullOrEmpty(r.Reason) && r.Consumers is { Length: 0 }) == 1)
                .ShouldBeTrue("C1313 " + suiteId + "-rc-only");
        }
        roles.Count(r => string.Equals(r.Role, "primary", StringComparison.OrdinalIgnoreCase)).ShouldBe(10 + extra + optIn + rcOnly, "C1313 primary-count");
        assembliesOwned.ShouldBeTrue("C1313 standalone-assembly-ownership");
        ownedProbes.Count.ShouldBe(2, "C1313 probe-ownership");
        authority.RequiredSuites.Length.ShouldBe(12 + extra + rcOnly, "C1313 release-authority-suites");
        authority.RequiredSuites.ShouldContain("markdown-pdf", "C1313 release-authority-markdown-pdf");
        nightly.Length.ShouldBe(10 + extra, "C1313 nightly-suites");
        var catalog = Catalog(policy);
        C1313.Dicts(Set(catalog, "core")["members"]).Count().ShouldBe(7, "C1313 seven-method-core");

        using var fixture = NightlyFixture.Create("c1313-universe");
        var root = fixture.PathOf("universe");
        foreach (var path in census.Disk.Append("tests/New.Fixture/New.Fixture.csproj"))
        {
            var file = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "<Project><IsTestProject>true</IsTestProject></Project>");
        }
        var bad = NightlyPolicy.TestProjectUniverse(root, policy.Object);
        (!bad.Ok && bad.Missing.Contains("tests/New.Fixture/New.Fixture.csproj")).ShouldBeTrue("C1313 unclassified-project");

        catalog["catalogHash"] = new string('0', 64);
        NightlyDiagnosticCases.Refusal(() => TestSelectionCatalog.Assert(catalog)).ShouldBe("catalog-hash-stale", "C1313 stale-catalog-refused");
    }

    [Test]
    public void C1313_LiveEligibility()
    {
        var policy = NightlyPolicy.Read(Repo, "");
        var catalog = Catalog(policy);
        string[] classes = ["ClaudeHeadedLongTests", "GrokMidTurnInterruptCanaryTests", "GrokSizeCaptureTests", "HerdrPaneDisposalGuardedLiveTests"];
        var rcExclusions = policy.Object.Profiles["rc"].Exclusions;
        var exclusions = rcExclusions.Where(e => classes.Contains(e.Class)).ToList();
        (exclusions.Count == 4 && exclusions.All(e => string.Equals(e.Owner, "CARD-1313", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(e.Reason)))
            .ShouldBeTrue("C1313 live-obligations-visible");
        var live = C1313.Dicts(catalog["sets"]).Where(s => s["id"] is "provider.claude.tui-live" or "provider.grok.tui-live" or "desktop.herdr").ToList();
        (live.Count == 3 && live.All(s => string.Equals(s["eligibility"] as string, "manual", StringComparison.OrdinalIgnoreCase))
            && live.SelectMany(s => C1313.Dicts(s["members"])).Any(m => m["class"] as string == "Antiphon.Tests.Agents.ClaudeEffortPromptCanaryTests"))
            .ShouldBeTrue("C1313 live-gates-owned");
        var linux = Set(catalog, "pdf.linux");
        var members = C1313.Dicts(linux["members"]).ToList();
        var missing = members.Where(m =>
        {
            var simple = PsValue.Str(m["class"]).Split('.')[^1];
            return rcExclusions.Count(e => e.Suite == "markdown-pdf" && e.Class == simple && e.Methods.Contains(PsValue.Str(m["method"]))) != 1;
        }).ToList();
        (C1313.Strings(linux["platforms"]).Contains("linux") && members.Count == 3 && missing.Count == 0).ShouldBeTrue("C1313 other-os-obligation");

        ((IDictionary)Set(catalog, "core")["resources"]!)["api"] = "unknown";
        catalog["catalogHash"] = TestSelectionCatalog.Hash(catalog);
        NightlyDiagnosticCases.Refusal(() => TestSelectionCatalog.Assert(catalog)).ShouldBe("unknown-resource", "C1313 unknown-resource-ineligible");
    }

    [Test]
    public void C1313_MixedDeliveryInventory()
    {
        var policy = NightlyPolicy.Read(Repo, "");
        var exclusions = NightlyPolicy.ProfileExclusions(policy.Object, "rc", "agents-pty", "windows");
        const string type = "ClaudeVerifiedDeliveryTests";
        var fake = new PlainObject(("Uid", "fake"), ("ClassName", "Antiphon.Agents.Pty.Tests." + type), ("Type", type),
            ("Method", "Fake_evidence_appears_then_submit_completes_a_turn"), ("Categories", Array.Empty<object>()));
        var real = new PlainObject(("Uid", "real"), ("ClassName", "Antiphon.Agents.Pty.Tests." + type), ("Type", type),
            ("Method", "Real_evidence_appears_then_submit_completes_a_turn"), ("Categories", new object[] { "OptIn", "Headed" }));
        (NightlyDiagnosticCases.S(NightlyCensus.Disposition(fake, exclusions, true), "Disposition") == "required"
            && NightlyDiagnosticCases.S(NightlyCensus.Disposition(real, exclusions, true), "Disposition") == "excluded").ShouldBeTrue("C1313 fake-required-real-excluded");
        var catalog = Catalog(policy);
        var oracles = C1313.Dicts(catalog["sets"]).Where(s => s["id"] is "provider.codex.vendor-offline" or "provider.grok.vendor-offline").ToList();
        (oracles.Count == 2 && oracles.All(s =>
        {
            var resources = (IDictionary)s["resources"]!;
            return string.Equals(resources["api"] as string, "none", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(resources["vendorExecutable"] as string, "none", StringComparison.OrdinalIgnoreCase)
                && string.Equals(s["eligibility"] as string, "manual", StringComparison.OrdinalIgnoreCase);
        })).ShouldBeTrue("C1313 vendor-oracles-are-not-fakes");
    }
}
