using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(30_000)]
public sealed class PtyHostAdoptionStopTests
{
    [Test]
    public async Task Missing_socket_never_stops_the_foreign_process_inside_the_liveness_window(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true, listen: false);
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath)!;
        (manifest with { HostStartTimeUtc = manifest.HostStartTimeUtc.AddSeconds(-1) }).SaveAtomic(world.ManifestPath);
        new SystemProcessLivenessProbe().IsAlive(world.StandIn.Id, manifest.HostStartTimeUtc.AddSeconds(-1)).ShouldBeTrue();

        (await world.AdoptAsync(ct: ct)).ShouldBe(0);

        AssertSpared(world, world.SessionId, world.ManifestPath);
    }

    [Test]
    public async Task Failed_adoption_stops_the_matching_host(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath)!;
        manifest.HostPid.ShouldBe(world.StandIn.Id);
        manifest.HostIdentity.ShouldNotBeNull();
        manifest.HostIdentity.Image.ShouldBe(world.StandIn.MainModule!.FileName);
        manifest.HostStartTimeUtc.ShouldNotBe(default);
        if (OperatingSystem.IsLinux())
        {
            var live = LinuxProcessIdentity.TryRead(world.StandIn.Id).ShouldNotBeNull();
            manifest.HostIdentity.LinuxStartTicks.ShouldBe(live.StartTicks);
            manifest.HostIdentity.BootId.ShouldBe(live.BootId);
            manifest.HostIdentity.PidNamespace.ShouldBe(new FileInfo("/proc/self/ns/pid").LinkTarget);
        }
        else
        {
            manifest.HostStartTimeUtc.ShouldBe(world.StandIn.StartTime.ToUniversalTime());
            Guid.Parse(manifest.HostIdentity.BootId).ShouldNotBe(Guid.Empty);
        }
        world.StandIn.HasExited.ShouldBeFalse();

        (await world.AdoptAsync(ct: ct)).ShouldBe(0);

        world.Requests.ShouldContain(nameof(StatusRequestMessage));
        world.StandIn.WaitForExit(5_000).ShouldBeTrue(world.Logger.Text);
        world.Runtime.Get(world.SessionId).Status.ShouldBe("Exited");
        File.Exists(world.ManifestPath).ShouldBeFalse();
        File.Exists(world.ManifestPath + ".unproven").ShouldBeFalse();
    }

    [Test]
    [Arguments("missing-start")]
    [Arguments("legacy")]
    [Arguments("boot")]
    [Arguments("generation")]
    [Arguments("image")]
    [Arguments("session")]
    [Arguments("namespace")]
    public async Task A_real_host_without_matching_manifest_proof_survives(string variant, CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var row = JsonNode.Parse(File.ReadAllText(world.ManifestPath))!.AsObject();
        var id = world.SessionId;
        var proof = row["hostIdentity"].ShouldNotBeNull();
        switch (variant)
        {
            case "missing-start":
                row.Remove("hostStartTimeUtc").ShouldBeTrue();
                row.ContainsKey("hostStartTimeUtc").ShouldBeFalse();
                break;
            case "legacy": row.Remove("hostIdentity"); break;
            case "boot": proof["bootId"] = Guid.NewGuid().ToString(); break;
            case "generation":
                if (OperatingSystem.IsLinux()) proof["linuxStartTicks"] = 1;
                else row["hostStartTimeUtc"] = world.StandIn.StartTime.ToUniversalTime().AddSeconds(-1);
                break;
            case "image": proof["image"] = Path.Combine(world.Root, Path.GetFileName(world.StandIn.MainModule!.FileName)); break;
            case "namespace": proof["pidNamespace"] = "pid:[0]"; break;
            case "session":
                id = Guid.NewGuid();
                row["sessionId"] = id;
                // A bad pipe fails before hello, so only the host's own argv can name its session.
                row["pipeName"] = "";
                File.Delete(world.ManifestPath);
                break;
            default: throw new ArgumentException(variant);
        }
        var path = PtyHostManifest.PathFor(world.Settings.PtyHostManifestDir, id);
        File.WriteAllText(path, row.ToJsonString());

        (await world.AdoptAsync(ct: ct)).ShouldBe(0);

        AssertSpared(world, id, path);
    }

    [Test]
    public async Task A_different_peer_echoing_the_legacy_greeting_gains_no_kill_authority(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync(
            status: PtyHostStrangerWorld.StatusReplyMode.Running);
        var row = JsonNode.Parse(File.ReadAllText(world.ManifestPath))!.AsObject();
        row.Remove("hostIdentity");
        File.WriteAllText(world.ManifestPath, row.ToJsonString());
        (await world.AdoptAsync(ct: ct)).ShouldBe(1);

        await world.Runtime.KillAsync(world.SessionId, TimeSpan.Zero, ct);

        world.StandIn.HasExited.ShouldBeFalse();
        world.Logger.Text.ShouldContain("pty_host_stop_unproven");
        world.Runtime.Get(world.SessionId).Status.ShouldBe("Running");
        File.Exists(world.ManifestPath).ShouldBeTrue();
        File.Exists(world.ManifestPath + ".unproven").ShouldBeFalse();
    }

    [Test]
    public async Task Unproven_live_host_blocks_relaunch_until_observed_dead(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath)! with { HostIdentity = null };
        manifest.SaveAtomic(world.ManifestPath);
        (await world.AdoptAsync(ct: ct)).ShouldBe(0);
        var request = new RunnerLaunchRequest(world.SessionId, TestShell.ShellPath, TestShell.InteractiveArgs,
            new Dictionary<string, string>(), world.Root, 80, 24);
        // Fail before a regressed runner could actually spawn a second agent on this id.
        var refusal = await Should.ThrowAsync<InvalidOperationException>(() => world.Runtime.StartAsync(request,
            () => throw new ShouldAssertException("Relaunch reached process creation with the old host alive"), ct));
        refusal.Message.ShouldContain("already running");
        AssertSpared(world, world.SessionId, world.ManifestPath);
        PtyHostManifest.TryLoad(world.ManifestPath).ShouldBe(manifest);

        world.StandIn.Kill(entireProcessTree: true);
        await world.StandIn.WaitForExitAsync(ct);
        var probe = new SystemProcessLivenessProbe();
        (await world.Runtime.SweepVanishedSessionsAsync(probe, ct)).ShouldBe([world.SessionId]);
        world.Runtime.Get(world.SessionId).ExitReason.ShouldBe("ProcessVanished");
        world.ExitedEvents(world.SessionId).ShouldBe(1);
        File.Exists(world.ManifestPath).ShouldBeFalse();
    }

    [Test]
    public async Task Three_hosts_greet_in_parallel_and_a_silent_one_is_held_then_retried(CancellationToken ct)
    {
        await using var silent = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true);
        await using var second = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true);
        await using var third = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true);
        foreach (var peer in new[] { second, third })
            File.Copy(peer.ManifestPath, PtyHostManifest.PathFor(silent.Settings.PtyHostManifestDir, peer.SessionId));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var startup = silent.AdoptAsync(ct: deadline.Token);
        try
        {
            // No peer answers until all three are connected, independent of directory order.
            var greetings = Task.WhenAll(silent.GreetingReceived.Task, second.GreetingReceived.Task, third.GreetingReceived.Task);
            (await Task.WhenAny(greetings, Task.Delay(TimeSpan.FromSeconds(4), ct))).ShouldBeSameAs(greetings,
                "one unanswered greeting must not serialize the startup sweep");
            second.Answer(second.SessionId, second.HostInstance);
            third.Answer(third.SessionId, third.HostInstance);
            (await startup.WaitAsync(TimeSpan.FromSeconds(8), ct)).ShouldBe(2);
            var runtime = silent.Runtime;
            runtime.List().Count(s => s.Status == "Running").ShouldBe(2);
            AssertSpared(silent, silent.SessionId, silent.ManifestPath);

            silent.Answer(silent.SessionId, silent.HostInstance);
            (await runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBeEmpty();
            runtime.Get(silent.SessionId).Status.ShouldBe("Running");
            runtime.Get(silent.SessionId).Pending.ShouldBeNull();
            silent.Connections.ShouldBe(2);
            silent.ExitedEvents(silent.SessionId).ShouldBe(0);
        }
        finally
        {
            deadline.Cancel();
            await ((Task)startup).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Stop_ends_both_adopted_host_and_nonreading_agent(bool legacy, CancellationToken ct)
    {
        var root = TestSessionLogRoot.Create("c1653-peer");
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 1 };
        var logger = new PtyHostStrangerWorld.RecordingLogger();
        var id = Guid.NewGuid();
        var path = PtyHostManifest.PathFor(settings.PtyHostManifestDir, id);
        var request = OperatingSystem.IsWindows()
            ? new RunnerLaunchRequest(id, Path.Combine(Environment.SystemDirectory, "ping.exe"),
                ["-n", "120", "127.0.0.1"], new Dictionary<string, string>(), root, 80, 24)
            : new RunnerLaunchRequest(id, TestShell.ShellPath, ["-c", "trap '' HUP; stty raw -echo && exec sleep 120"],
                new Dictionary<string, string>(), root, 80, 24);
        RunnerSessionDto launched;
        using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "c1653-owned-real-host-launch"))
        await using (var first = new SessionRunnerRuntime(Options.Create(settings), logger))
            launched = await first.StartAsync(request, ct);
        var owned = TestSessionTeardown.CaptureHost(launched);
        using var child = Process.GetProcessById(launched.Pid.ShouldNotBeNull());
        var agent = (child.Id, child.StartTime.ToUniversalTime());
        try
        {
            var manifest = PtyHostManifest.TryLoad(path).ShouldNotBeNull();
            manifest.HostIdentity.ShouldNotBeNull();
            if (legacy)
            {
                var row = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                row.Remove("hostIdentity").ShouldBeTrue();
                File.WriteAllText(path, row.ToJsonString());
                if (OperatingSystem.IsLinux())
                    File.Delete(PtyHostProcessIdentity.StopPipe(manifest.PipeName, manifest.HostInstanceId!.Value));
            }
            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), logger);
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "c1653-owned-real-host-adoption"))
                (await runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBe(1);
            runtime.Get(id).Pid.ShouldBe(child.Id);
            if (!legacy && OperatingSystem.IsLinux())
            {
                using var wrong = new NamedPipeClientStream(".",
                    PtyHostProcessIdentity.StopPipe(manifest.PipeName, manifest.HostInstanceId!.Value),
                    PipeDirection.InOut, PipeOptions.Asynchronous);
                await wrong.ConnectAsync(1000, ct);
                await wrong.WriteAsync(Guid.NewGuid().ToByteArray(), ct);
                (await wrong.ReadAsync(new byte[1], ct)).ShouldBe(0);
                child.HasExited.ShouldBeFalse();
            }

            await runtime.SendInputAsync(id, new string('a', 20 * 1024), ct);
            var blocked = runtime.SendInputAsync(id, new string('b', 1024 * 1024), ct);
            blocked.IsCompleted.ShouldBeFalse();
            var stopped = await runtime.KillAsync(id, TimeSpan.Zero, ct);
            await blocked.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            logger.Text.ShouldContain("did not confirm a kill");
            stopped.Status.ShouldBe("Exited", logger.Text);
            await TestSessionTeardown.AssertHostGoneAsync(owned, TimeSpan.FromSeconds(2));
            child.WaitForExit(2000).ShouldBeTrue("the agent must also end");
            await runtime.ReleaseSlotAsync(id, "session-stop", TimeSpan.FromSeconds(2), ct);
            File.Exists(path).ShouldBeFalse();
            File.Exists(path + ".unproven").ShouldBeFalse();
        }
        finally
        {
            TestSessionTeardown.KillHost(owned);
            TestSessionTeardown.KillHost(agent);
        }
    }

    private static void AssertSpared(PtyHostStrangerWorld world, Guid id, string path)
    {
        world.StandIn.HasExited.ShouldBeFalse();
        world.Runtime.Get(id).Status.ShouldBe("Starting");
        world.Runtime.Get(id).Pending.ShouldBe("pty_host_stop_unproven");
        world.ExitedEvents(id).ShouldBe(0);
        world.Runtime.Get(id).ExitStopIntent.ShouldBeNull();
        world.Logger.Text.ShouldContain("pty_host_stop_unproven");
        File.Exists(path).ShouldBeTrue();
        File.Exists(path + ".unproven").ShouldBeFalse();
    }
}
