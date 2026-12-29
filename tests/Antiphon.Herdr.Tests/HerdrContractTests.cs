using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// Herdr/Codex extraction slice 17b (owner direction 2026-12-04): the Herdr behaviour our placement and label-follow
/// code relies on, as one body run against BOTH a real isolated herdr and <see cref="FakeHerdrServer"/>
/// (<see cref="IHerdrContractTarget"/>). A green real row proves the fake faithful for that behaviour; a red real row
/// means the fake (and the code tested against it) models a herdr that no longer exists. The shape follows Claude's
/// FakeVsRealClipParityTests and ClaudeSubmitContractHarness in Antiphon.Agents.Pty.Tests.
/// <para>
/// The bodies are the former live probes: Live_herdr_creates_reuses_and_refuses_on_a_labelled_tab
/// (HerdrNamedTabPlacementLiveTests, CARD-0384 V-37) and Owned_tab_and_workspace_getters_support_rename_follow_validation
/// (HerdrLabelFollowLiveTests, CARD-0462 V-21). Both live classes are deleted: every assertion is here. Their fake-only
/// twins (HerdrNamedTabPlacementTests, the HerdrLabelFollow* classes) keep the scripted cases real herdr cannot
/// produce on demand.
/// </para>
/// <para>
/// The fake rows run in the ordinary (manual) herdr suite with no herdr installed. The real rows skip unless
/// <c>ANTIPHON_HEADED_TESTS=1</c> and stock herdr.exe is installed (or <c>ANTIPHON_HERDR_EXE</c> names a candidate);
/// they start their own <c>herdr --session &lt;unique&gt; server</c> and never dial the operator's herdr. Run them on a
/// herdr upgrade (docs/herdr-sessions.md "Contract tests"):
/// </para>
/// <code>
/// $env:ANTIPHON_HEADED_TESTS=1
/// dotnet run --project tests/Antiphon.Herdr.Tests -- --treenode-filter "/*/*/Herdr*ContractTests/*"
/// </code>
/// </summary>
[NotInParallel("Headed")]
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class HerdrContractTests
{
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Named_tab_placement_creates_reuses_and_refuses_on_a_labelled_tab(
        string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var cwd = Directory.CreateDirectory(Path.Combine(herdr.Root, "cwd")).FullName;
        var logs = Directory.CreateDirectory(Path.Combine(herdr.Root, "logs")).FullName;
        var label = $"antiphon-c384-{Guid.NewGuid():N}"[..28];
        await using var runtime = BuildRuntime(herdr, logs);

        var created = await client.WorkspaceCreateAsync(cwd, label, cancellationToken);
        var orch = await client.TabCreateAsync(created.WorkspaceId, cwd, env: null, "Orch", cancellationToken);
        try
        {
            await client.TabCloseAsync(created.Tab.TabId, cancellationToken);
        }
        catch (HerdrApiException)
        {
            await client.TabRenameAsync(created.Tab.TabId, "c384-root", cancellationToken);
        }

        var listed = await client.TabListAsync(created.WorkspaceId, cancellationToken);
        var orchTabs = listed.Where(t => string.Equals(t.Label, "Orch", StringComparison.OrdinalIgnoreCase)).ToList();
        orchTabs.Count.ShouldBe(1, $"[{target}] one Orch tab");
        orchTabs[0].PaneCount.ShouldBe(1, $"[{target}] the Orch tab has one pane");
        var pane = await client.PaneGetAsync(orch.InitialPaneId, cancellationToken);
        (pane.Cwd ?? "").Replace('/', '\\')
            .Contains(cwd.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            .ShouldBeTrue($"[{target}] pane cwd should be the disposable temp dir, was '{pane.Cwd}'");

        var opts = new HerdrLaunchOptions(
            WorkspaceKey: $"c384-{Guid.NewGuid():N}",
            WorkspaceLabel: label,
            WorkspaceCwd: cwd,
            PaneTitle: "c384-contract",
            AgentKind: HerdrAgentKinds.Claude,
            TabLabel: "Orch");
        var relaunch = await runtime.CheckHerdrPlacementAsync(
            new HerdrPlacementCheckRequest(Guid.NewGuid(), opts), cancellationToken);
        relaunch.Action.ShouldBe("relaunch", $"[{target}] an idle labelled tab is relaunched in place");
        relaunch.TabId.ShouldBe(orch.TabId);

        await herdr.ArrangeForegroundChildAsync(orch.InitialPaneId, cancellationToken);
        var proc = await client.PaneProcessInfoAsync(orch.InitialPaneId, cancellationToken);
        (proc.ForegroundProcesses ?? []).Any(p => proc.ShellPid is not int shell || p.Pid != shell)
            .ShouldBeTrue($"[{target}] the typed child is a non-shell foreground process");

        var occupied = await Should.ThrowAsync<HerdrLaunchException>(() =>
            runtime.CheckHerdrPlacementAsync(new HerdrPlacementCheckRequest(Guid.NewGuid(), opts), cancellationToken));
        occupied.Code.ShouldBe(HerdrProblemTypes.PaneOccupied, $"[{target}] an occupied labelled tab is refused");
        var still = await client.TabListAsync(created.WorkspaceId, cancellationToken);
        still.Any(t => t.TabId == orch.TabId).ShouldBeTrue($"[{target}] the refusal leaves the tab in place");
    }

    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(60_000)]
    public async Task Owned_tab_and_workspace_getters_support_rename_follow_validation(
        string target, CancellationToken cancellationToken)
    {
        HerdrContractTargets.SkipIfNotEligible(target);
        await using var herdr = await HerdrContractTargets.StartAsync(target, cancellationToken);
        HerdrContractTargets.AssertTarget(herdr);
        var client = herdr.Client;
        var root = herdr.Root;
        var label = "c462-" + Guid.NewGuid().ToString("N");
        var created = await client.WorkspaceCreateAsync(root, label, cancellationToken);
        var workspaceId = created.WorkspaceId;
        var tabId = created.Tab.TabId;
        try
        {
            foreach (var stage in new[] { "before", "after" })
            {
                if (stage == "after")
                {
                    await client.TabRenameAsync(tabId, label + "-tab", cancellationToken);
                    // Operator-fixture action, never part of the production observer.
                    await client.SendRequestAsync(
                        "workspace.rename", new { workspace_id = workspaceId, label = label + "-workspace" }, cancellationToken);
                }

                var rawTab = await client.SendRequestAsync("tab.get", new { tab_id = tabId }, cancellationToken);
                var rawWorkspace = await client.SendRequestAsync("workspace.get", new { workspace_id = workspaceId }, cancellationToken);
                Console.WriteLine($"[{target}] V-21 {stage} tab.get {rawTab.GetRawText()}");
                Console.WriteLine($"[{target}] V-21 {stage} workspace.get {rawWorkspace.GetRawText()}");
                var tab = await client.TabGetAsync(tabId, cancellationToken);
                var ws = await client.WorkspaceGetAsync(workspaceId, cancellationToken);
                tab.TabId.ShouldBe(tabId);
                tab.WorkspaceId.ShouldBe(workspaceId);
                ws.WorkspaceId.ShouldBe(workspaceId);
                tab.PaneCount.ShouldBe(1, $"[{target}] {stage}");
                var pick = new HerdrNamedTabResolver(HerdrNamedTabResolver.HostLabelComparer).PickUniqueSinglePaneTab(
                    await client.TabListAsync(workspaceId, cancellationToken),
                    await client.PaneListAsync(workspaceId, cancellationToken),
                    workspaceId,
                    tab.Label);
                pick.ShouldNotBeNull($"[{target}] {stage}: the tab label resolves to one single-pane tab")
                    .Pane.PaneId.ShouldBe(created.RootPane.PaneId);
                if (stage == "after")
                {
                    tab.Label.ShouldBe(label + "-tab", $"[{target}] tab.get follows tab.rename");
                    ws.Label.ShouldBe(label + "-workspace", $"[{target}] workspace.get follows workspace.rename");
                    await using var runtime = BuildRuntime(herdr, Path.Combine(root, "logs"));
                    var result = await runtime.CheckHerdrPlacementAsync(
                        new(Guid.NewGuid(), new("c462-unused", ws.Label, root, "fixture", TabLabel: tab.Label)),
                        cancellationToken);
                    result.TabId.ShouldBe(tabId, $"[{target}] placement finds the renamed tab");
                    result.PaneId.ShouldBe(created.RootPane.PaneId);
                }
            }
        }
        finally
        {
            await client.ChangeAsync(CancellationToken.None, token =>
                client.SendRequestAsync("workspace.close", new { workspace_id = workspaceId }, token));
        }
    }

    private static SessionRunnerRuntime BuildRuntime(IHerdrContractTarget herdr, string logs) =>
        new(
            Options.Create(new SessionRunnerSettings { SessionLogPath = logs, PtyHostLingerHours = 0.02 }),
            NullLogger<SessionRunnerRuntime>.Instance,
            herdr.Client,
            herdr.ProcessProbe);
}
