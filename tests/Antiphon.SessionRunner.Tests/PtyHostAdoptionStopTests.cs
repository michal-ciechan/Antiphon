using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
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
        var held = await world.Runtime.KillAsync(world.SessionId, TimeSpan.Zero, ct);
        held.Status.ShouldBe("Starting");
        var generationStop = await world.Runtime.KillGenerationAsync(world.SessionId,
            held.AcceptedStartedAt.ShouldNotBeNull(), TimeSpan.Zero, ct);
        generationStop.Outcome.ShouldBe(KillGenerationOutcomes.ExitUnconfirmed);
        generationStop.Message.ShouldContain(world.StandIn.Id.ToString());
        var refusal = await Should.ThrowAsync<InvalidOperationException>(() =>
            world.Runtime.ReleaseSlotAsync(world.SessionId, "missing socket", TimeSpan.Zero, ct));
        refusal.Message.ShouldContain(world.StandIn.Id.ToString());
        refusal.Message.ShouldContain("socket");
        AssertSpared(world, world.SessionId, world.ManifestPath);
    }

    [Test]
    public async Task Failed_status_holds_the_matching_host_until_generation_stop(CancellationToken ct)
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
        AssertSpared(world, world.SessionId, world.ManifestPath);
        var generation = manifest.AcceptedStartedAt.ShouldNotBeNull();
        var stale = await world.Runtime.KillGenerationAsync(world.SessionId, generation.AddSeconds(-1), TimeSpan.Zero, ct);
        stale.Outcome.ShouldBe(KillGenerationOutcomes.Mismatch);
        world.StandIn.HasExited.ShouldBeFalse();
        var stop = await world.Runtime.KillGenerationAsync(world.SessionId, generation, TimeSpan.Zero, ct);
        stop.Outcome.ShouldBe(KillGenerationOutcomes.Killed);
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
        proof["image"]!.GetValue<string>().ShouldBe(world.StandIn.MainModule!.FileName);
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

        if (variant is "boot" or "generation" or "namespace")
        {
            world.StandIn.HasExited.ShouldBeFalse();
            world.Runtime.Get(id).ExitReason.ShouldBe("ProcessVanished");
            world.Runtime.Get(id).ExitStopIntent.ShouldBeNull();
            world.ExitedEvents(id).ShouldBe(1);
            world.Runtime.LiveSessionCount.ShouldBe(0);
            File.Exists(path).ShouldBeFalse();
            world.Connections.ShouldBe(0);
        }
        else
        {
            AssertSpared(world, id, path);
            var stop = await world.Runtime.KillAsync(id, TimeSpan.Zero, ct);
            stop.Status.ShouldBe("Starting");
            AssertSpared(world, id, path);
        }
        world.Runtime.StopIntents.Snapshot(id, world.Runtime.Get(id).AcceptedStartedAt.ShouldNotBeNull()).ShouldBeNull();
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
    public async Task A_legacy_peer_that_named_a_different_instance_cannot_be_stopped_by_pid(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var original = PtyHostManifest.TryLoad(world.ManifestPath).ShouldNotBeNull();
        var stale = original with
        {
            PipeName = PtyHostProtocol.PipeNameFor(world.SessionId),
            HostIdentity = null,
            HostInstanceId = Guid.NewGuid(),
        };
        stale.HostInstanceId.ShouldNotBe(original.HostInstanceId);
        stale.SaveAtomic(world.ManifestPath);
        (await world.AdoptAsync(ct: ct)).ShouldBe(0);
        world.Runtime.Get(world.SessionId).Pending.ShouldBe("pty_host_identity_unproven");
        (await world.Runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBeEmpty();

        var stopped = await world.Runtime.KillAsync(world.SessionId, TimeSpan.Zero, ct);
        world.StandIn.HasExited.ShouldBeFalse();
        stopped.Status.ShouldBe("Starting");
        stopped.PendingMessage.ShouldContain("greeting");
        world.ExitedEvents(world.SessionId).ShouldBe(0);
        PtyHostManifest.TryLoad(world.ManifestPath).ShouldBe(stale);
    }

    [Test]
    public async Task Unproven_live_host_blocks_relaunch_until_observed_dead(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath)! with { HostIdentity = null };
        manifest.SaveAtomic(world.ManifestPath);
        (await world.AdoptAsync(ct: ct)).ShouldBe(0);
        await AssertRelaunchRefused(world, ct);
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
    public Task Stop_ends_both_adopted_host_and_nonreading_agent(bool legacy, CancellationToken ct) =>
        CheckAdoptedStopAsync(legacy, StopScenario.BlockedInput, ct);

    [Test]
    public Task A_changed_image_path_preserves_the_running_host_agent_and_manifest(CancellationToken ct) =>
        CheckAdoptedStopAsync(false, StopScenario.ChangedImage, ct);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task Generation_stop_ends_host_and_agent_even_with_the_host_frozen_on_Linux(bool legacy, CancellationToken ct) =>
        CheckAdoptedStopAsync(legacy, StopScenario.Generation, ct);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task An_idle_adopted_host_confirms_the_kill_itself_on_Windows(bool legacy, CancellationToken ct)
    {
        NativeWindowsGate.Require("A ConPTY host kills at once and reads its pipe apart from its agent's input");
        return CheckAdoptedStopAsync(legacy, StopScenario.IdleConfirm, ct);
    }

    private enum StopScenario { BlockedInput, ChangedImage, Generation, IdleConfirm }

    private static async Task CheckAdoptedStopAsync(bool legacy, StopScenario scenario, CancellationToken ct)
    {
        var root = TestSessionLogRoot.Create("c1653-peer");
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 1 };
        var logger = new PtyHostStrangerWorld.RecordingLogger();
        var id = Guid.NewGuid();
        var path = PtyHostManifest.PathFor(settings.PtyHostManifestDir, id);
        var request = Nonreader(id, root);
        if (scenario != StopScenario.BlockedInput)
            request = request with { AcceptedStartedAt = SessionGeneration.Normalize(DateTime.UtcNow) };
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
            var identity = manifest.HostIdentity.ShouldNotBeNull();
            var pid = owned.ShouldNotBeNull().Pid;
            manifest.HostPid.ShouldBe(pid);
            if (legacy)
            {
                var row = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                row.Remove("hostIdentity").ShouldBeTrue();
                File.WriteAllText(path, row.ToJsonString());
                manifest = manifest with { HostIdentity = null };
                if (OperatingSystem.IsLinux())
                    File.Delete(PtyHostProcessIdentity.StopPipe(manifest.PipeName, manifest.HostInstanceId!.Value));
            }
            if (scenario == StopScenario.ChangedImage && OperatingSystem.IsLinux())
            {
                var shadow = Directory.GetDirectories(settings.PtyHostBinDir).Single();
                Path.GetDirectoryName(identity.Image).ShouldBe(shadow);
                Directory.Delete(shadow, recursive: true);
                new FileInfo($"/proc/{pid}/exe").LinkTarget.ShouldBe(identity.Image + " (deleted)");
            }
            else if (scenario == StopScenario.ChangedImage)
            {
                // Windows locks a running executable. Give the manifest a stale path instead.
                var stale = Path.Combine(root, Path.GetFileName(identity.Image));
                manifest = manifest with { HostIdentity = identity with { Image = stale } };
                manifest.SaveAtomic(path);
            }

            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), logger);
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "c1653-owned-real-host-adoption"))
                (await runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBe(1, logger.Text);
            var adopted = runtime.Get(id);
            adopted.Status.ShouldBe("Running");
            adopted.HostPid.ShouldBe(pid);
            adopted.Pid.ShouldBe(child.Id);
            child.HasExited.ShouldBeFalse();
            PtyHostManifest.TryLoad(path).ShouldBe(manifest);

            if (scenario == StopScenario.BlockedInput)
            {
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
                if (OperatingSystem.IsWindows())
                {
                    // A Windows host reads its pipe apart from the ConPTY input it cannot deliver. It usually confirms the
                    // kill and reports the exit code itself; on a busy machine the confirmation can miss the bound and the
                    // CARD-2780 fallback ends the tree, recording no code. Either path must end both processes (below).
                    if (!logger.Text.Contains("did not confirm a kill", StringComparison.OrdinalIgnoreCase))
                        stopped.ExitCode.ShouldNotBeNull(logger.Text);
                    stopped.ExitReason.ShouldBe("KilledByRequest", logger.Text);
                }
                else
                    logger.Text.ShouldContain("did not confirm a kill");
                stopped.Status.ShouldBe("Exited", logger.Text);
            }
            else if (scenario == StopScenario.IdleConfirm)
            {
                // Nothing blocks this host. Windows kills at once and the timeout only bounds the wait, so a generous
                // bound removes the clock: a host that stops confirming kills fails here instead of hiding in the fallback.
                var stopped = await runtime.KillAsync(id, TimeSpan.FromSeconds(10), ct);
                logger.Text.ShouldNotContain("did not confirm a kill");
                stopped.ExitCode.ShouldNotBeNull(logger.Text);
                stopped.ExitReason.ShouldBe("KilledByRequest", logger.Text);
                stopped.Status.ShouldBe("Exited", logger.Text);
            }
            else
            {
                if (OperatingSystem.IsLinux())
                {
                    // Force the verified fallback, including when /proc reports a deleted executable.
                    const int sigStop = 19;
                    Signal(pid, sigStop).ShouldBe(0);
                    while (!File.ReadLines($"/proc/{pid}/status").Any(line => line.StartsWith("State:\tT", StringComparison.Ordinal)))
                        await Task.Delay(10, ct);
                }
                var stop = await runtime.KillGenerationAsync(id, request.AcceptedStartedAt.ShouldNotBeNull(), TimeSpan.Zero, ct);
                stop.Outcome.ShouldBe(KillGenerationOutcomes.Killed, logger.Text);
            }
            await TestSessionTeardown.AssertHostGoneAsync(owned, TimeSpan.FromSeconds(2));
            child.WaitForExit(2000).ShouldBeTrue("the agent must also end");
            runtime.LiveSessionCount.ShouldBe(0);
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

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);

    [Test]
    public async Task Four_resyncs_hold_the_host_until_the_next_sweep(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync(status: PtyHostStrangerWorld.StatusReplyMode.Resync);
        (await world.AdoptAsync(ct: ct)).ShouldBe(0);
        world.Requests.Count(r => r == nameof(AttachMessage)).ShouldBe(4);
        AssertSpared(world, world.SessionId, world.ManifestPath, "pty_host_attach_resync");
        world.Runtime.Get(world.SessionId).PendingMessage.ShouldContain("output");
        await AssertRelaunchRefused(world, ct);
        (await world.Runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBeEmpty();
        world.Runtime.Get(world.SessionId).Status.ShouldBe("Running");
        world.Connections.ShouldBe(2);
        world.StandIn.HasExited.ShouldBeFalse();
        world.ExitedEvents(world.SessionId).ShouldBe(0);
    }

    [Test]
    [Arguments("sweep")]
    [Arguments("stop")]
    [Arguments("release")]
    public async Task Reused_pid_inside_the_window_frees_the_held_seat(string action, CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true);
        var probe = new SystemProcessLivenessProbe();
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath).ShouldNotBeNull();
        var identity = PtyHostProcessIdentity.TryRead(world.StandIn.Id, world.StandIn.MainModule!.FileName).ShouldNotBeNull();
        var stale = manifest with
        {
            HostStartTimeUtc = manifest.HostStartTimeUtc.AddSeconds(-1),
            HostIdentity = OperatingSystem.IsLinux() ? identity with { LinuxStartTicks = identity.LinuxStartTicks - 1 } : identity,
        };
        probe.IsAlive(stale.HostPid, stale.HostStartTimeUtc).ShouldBeTrue();
        stale.SaveAtomic(world.ManifestPath);
        var held = SessionRunnerRuntime.RunnerSession.CreatePendingConflict(stale, world.Settings,
            new SessionRunnerEventHub(), world.Logger, "pty_host_stop_unproven");
        world.Runtime.Track(held);
        world.Runtime.LiveSessionCount.ShouldBe(1);
        if (action == "sweep")
            (await world.Runtime.SweepVanishedSessionsAsync(probe, ct)).ShouldBe([world.SessionId]);
        else if (action == "stop")
            (await world.Runtime.KillAsync(world.SessionId, TimeSpan.Zero, ct)).ExitReason.ShouldBe("ProcessVanished");
        else
            (await world.Runtime.ReleaseSlotAsync(world.SessionId, "gone", TimeSpan.Zero, ct)).Status.ShouldBe("Exited");
        world.Runtime.LiveSessionCount.ShouldBe(0);
        world.StandIn.HasExited.ShouldBeFalse();
        world.Connections.ShouldBe(0);
        File.Exists(world.ManifestPath).ShouldBeFalse();
        // Test admission without starting another agent.
        var sentinel = new InvalidOperationException("reached launch");
        (await Should.ThrowAsync<InvalidOperationException>(() => world.Runtime.StartAsync(
            Relaunch(world), () => throw sentinel, ct))).ShouldBeSameAs(sentinel);
        world.StandIn.HasExited.ShouldBeFalse();
    }

    [Test]
    [Arguments("sweep")]
    [Arguments("restart")]
    [Arguments("release")]
    [Arguments("stop")]
    [Arguments("relaunch")]
    public async Task Unreadable_record_is_recoverable(string action, CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true);
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath).ShouldNotBeNull();
        File.WriteAllText(world.ManifestPath, "");
        var probe = new SystemProcessLivenessProbe();
        (await world.AdoptAsync(ct: ct)).ShouldBe(0);
        world.Runtime.LiveSessionCount.ShouldBe(1);
        if (action == "release")
        {
            await world.Runtime.ReleaseSlotAsync(world.SessionId, "clear unreadable", TimeSpan.Zero, ct);
            world.Runtime.List().ShouldBeEmpty();
            File.Exists(world.ManifestPath).ShouldBeFalse();
            await world.RestartAsync();
            (await world.AdoptAsync(ct: ct)).ShouldBe(0);
            world.Runtime.List().ShouldBeEmpty();
        }
        else if (action == "stop")
        {
            var held = await world.Runtime.KillAsync(world.SessionId, TimeSpan.Zero, ct);
            held.Status.ShouldBe("Starting");
            held.Pending.ShouldBe("pty_host_manifest_unreadable");
            var error = await Should.ThrowAsync<HerdrBackendUnavailableException>(() =>
                world.Runtime.SendInputAsync(world.SessionId, "x", ct));
            error.Message.ShouldContain("unreadable");
            error.Message.ShouldContain("release");
            File.Exists(world.ManifestPath).ShouldBeTrue();
        }
        else if (action == "relaunch")
        {
            await AssertRelaunchRefused(world, ct);
            File.ReadAllText(world.ManifestPath).ShouldBeEmpty();
        }
        else
        {
            (await world.Runtime.SweepVanishedSessionsAsync(probe, ct)).ShouldBeEmpty();
            world.Runtime.LiveSessionCount.ShouldBe(1);
            if (action == "restart") await world.RestartAsync();
            world.Answer(world.SessionId, world.HostInstance);
            manifest.SaveAtomic(world.ManifestPath);
            if (action == "restart") (await world.AdoptAsync(ct: ct)).ShouldBe(1);
            else (await world.Runtime.SweepVanishedSessionsAsync(probe, ct)).ShouldBeEmpty();
            var running = world.Runtime.Get(world.SessionId);
            running.Status.ShouldBe("Running");
            running.AcceptedStartedAt.ShouldBe(manifest.AcceptedStartedAt);
            running.Pid.ShouldBe(world.StandIn.Id);
            world.ExitedEvents(world.SessionId).ShouldBe(0);
        }
        world.StandIn.HasExited.ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Held_host_and_agent_end_on_an_explicit_request(bool legacy, CancellationToken ct)
    {
        var root = TestSessionLogRoot.Create("c1653-peer");
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 1 };
        var logger = new PtyHostStrangerWorld.RecordingLogger();
        var id = Guid.NewGuid();
        var path = PtyHostManifest.PathFor(settings.PtyHostManifestDir, id);
        var first = new SessionRunnerRuntime(Options.Create(settings), logger);
        RunnerSessionDto launched;
        using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "c1653-owned-real-host-launch"))
            launched = await first.StartAsync(Nonreader(id, root), ct);
        var owned = TestSessionTeardown.CaptureHost(launched);
        using var child = Process.GetProcessById(launched.Pid.ShouldNotBeNull());
        var agent = (child.Id, child.StartTime.ToUniversalTime());
        try
        {
            // A blocked Linux server still owns its listening socket but cannot greet another client.
            // Windows has a single pipe instance. Force refusal before hello on a listening host there.
            await using (first)
            {
                if (OperatingSystem.IsLinux())
                    await first.SendInputAsync(id, new string('a', 20 * 1024), ct);
            }
            var manifest = PtyHostManifest.TryLoad(path).ShouldNotBeNull();
            manifest.HostIdentity.ShouldNotBeNull();
            if (legacy)
            {
                (manifest with { HostIdentity = null }).SaveAtomic(path);
                if (OperatingSystem.IsLinux())
                    File.Delete(PtyHostProcessIdentity.StopPipe(manifest.PipeName, manifest.HostInstanceId!.Value));
            }
            if (OperatingSystem.IsWindows())
            {
                settings.PtyHostPeerCheck = PtyHostPeerCheckMode.Enforce;
                PtyHostPeerPolicy.PeerReaderOverride.Value = _ => null;
            }
            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), logger);
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "c1653-owned-real-host-adoption"))
                (await runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBe(0, logger.Text);
            runtime.Get(id).Status.ShouldBe("Starting");
            child.HasExited.ShouldBeFalse();
            var stopped = legacy
                ? await runtime.ReleaseSlotAsync(id, "blocked host", TimeSpan.Zero, ct)
                : await runtime.KillAsync(id, TimeSpan.Zero, ct);
            stopped.Status.ShouldBe("Exited", logger.Text);
            await TestSessionTeardown.AssertHostGoneAsync(owned, TimeSpan.FromSeconds(2));
            child.WaitForExit(2000).ShouldBeTrue("the agent must also end");
            runtime.LiveSessionCount.ShouldBe(0);
            File.Exists(path).ShouldBeFalse();
        }
        finally
        {
            PtyHostPeerPolicy.PeerReaderOverride.Value = null;
            TestSessionTeardown.KillHost(owned);
            TestSessionTeardown.KillHost(agent);
        }
    }

    private static RunnerLaunchRequest Nonreader(Guid id, string root) =>
        OperatingSystem.IsWindows()
            ? new RunnerLaunchRequest(id, Path.Combine(Environment.SystemDirectory, "ping.exe"),
                ["-n", "120", "127.0.0.1"], new Dictionary<string, string>(), root, 80, 24)
            : new RunnerLaunchRequest(id, TestShell.ShellPath, ["-c", "trap '' HUP; stty raw -echo && exec sleep 120"],
                new Dictionary<string, string>(), root, 80, 24);

    private static RunnerLaunchRequest Relaunch(PtyHostStrangerWorld world) =>
        new(world.SessionId, TestShell.ShellPath, TestShell.InteractiveArgs, new Dictionary<string, string>(),
            world.Root, 80, 24);

    private static async Task AssertRelaunchRefused(PtyHostStrangerWorld world, CancellationToken ct)
    {
        var refusal = await Should.ThrowAsync<InvalidOperationException>(() => world.Runtime.StartAsync(Relaunch(world),
            () => throw new ShouldAssertException("Relaunch reached process creation with the old host alive"), ct));
        refusal.Message.ShouldContain("already running");
    }

    private static void AssertSpared(PtyHostStrangerWorld world, Guid id, string path, string reason = "pty_host_stop_unproven")
    {
        world.StandIn.HasExited.ShouldBeFalse();
        world.Runtime.Get(id).Status.ShouldBe("Starting");
        world.Runtime.Get(id).Pending.ShouldBe(reason);
        world.Runtime.Get(id).PendingMessage.ShouldContain(world.StandIn.Id.ToString());
        world.ExitedEvents(id).ShouldBe(0);
        world.Runtime.Get(id).ExitStopIntent.ShouldBeNull();
        world.Logger.Text.ShouldContain("pty_host_stop_unproven");
        File.Exists(path).ShouldBeTrue();
        File.Exists(path + ".unproven").ShouldBeFalse();
    }
}
