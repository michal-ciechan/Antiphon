using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2465 (GitHub #258): a herdr pane sidecar with an empty or whitespace <c>PaneId</c> cannot be
/// adopted (there is no pane to attach to). The startup adoption sweep must skip it with a warning
/// naming the sidecar file and still adopt the next valid sidecar, instead of letting the pane lock's
/// <see cref="ArgumentException"/> abort the whole sweep.
/// </summary>
[Category("Integration"), NotInParallel("SessionLiveness"), ParallelLimiter<ProcessSpawnLimit>]
public sealed class HerdrAdoptionEmptyPaneIdTests
{
    [Test, Arguments(""), Arguments("   ")]
    public async Task Adoption_sweep_skips_a_sidecar_without_a_pane_id_and_adopts_the_valid_one(string blankPaneId)
    {
        var root = TestSessionLogRoot.Create("adoption-tests");
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostDir = Path.Combine(root, "hosts") };
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        using var dummy = TestShell.StartDummy();
        // Directory.GetFiles order is not guaranteed; name the blank sidecar to sort first and the valid one
        // last (files are "<sessionId:N>.json"). Either order throws without the guard.
        var blankId = Guid.Parse("00000000-0000-0000-0000-000000002465");
        var validId = Guid.Parse("ffffffff-ffff-ffff-ffff-000000002465");
        var blank = new HerdrPaneSidecar { SessionId = blankId, WorkspaceKey = "c2465", WorkspaceId = "w2465", TabId = "t2465",
            PaneId = blankPaneId, ChildPid = dummy.Id, ShellPid = 1, LaunchedAtUtc = dummy.StartTime.ToUniversalTime(),
            Cwd = root, UpdatedAtUtc = DateTime.UtcNow };
        var blankPath = HerdrPaneSidecar.PathFor(root, blankId);
        blank.SaveAtomic(blankPath);
        var valid = new HerdrPaneSidecar { SessionId = validId, WorkspaceKey = "c2465", WorkspaceId = "w2465", TabId = "t2465",
            PaneId = "p2465", ChildPid = dummy.Id, ShellPid = 1, LaunchedAtUtc = dummy.StartTime.ToUniversalTime(),
            Cwd = root, UpdatedAtUtc = DateTime.UtcNow };
        valid.SaveAtomic(HerdrPaneSidecar.PathFor(root, validId));
        fake.Workspaces.Add(new FakeHerdrServer.WorkspaceState("w2465", "seed", 1, "t2465",
            [new FakeHerdrServer.TabState("t2465", "w2465", "1", 1,
                [new FakeHerdrServer.PaneState("p2465", "t2465", "w2465", "term_seed", null, null, null, null, null)])],
            new Dictionary<string, string>()));
        fake.SetPaneProcessInfo("p2465", 1, (dummy.Id, TestShell.ShellName));

        var logger = new PtyHostStrangerWorld.RecordingLogger();
        var runtime = new SessionRunnerRuntime(Options.Create(settings), logger,
            new HerdrClient(new HerdrSettings { Enabled = true, Session = fake.Session, SocketPath = fake.EndpointPath }),
            new SystemProcessLivenessProbe());
        try
        {
            await Should.NotThrowAsync(() => runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), CancellationToken.None));

            runtime.Get(validId).Status.ShouldBe("Running", "the valid sidecar after the blank one must still be adopted");
            runtime.List().ShouldNotContain(s => s.SessionId == blankId, "a sidecar with no pane id has nothing to adopt");
            logger.Text.ShouldContain(blankPath, customMessage: "the skip warning must name the sidecar file");
            File.Exists(blankPath).ShouldBeTrue("skipping is not deleting the operator's evidence");
        }
        finally
        {
            await runtime.DisposeAsync();
            if (!dummy.HasExited) dummy.Kill(true);
            await dummy.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
