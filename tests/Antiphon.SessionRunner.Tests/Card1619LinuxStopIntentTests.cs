using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[NativeLinuxOnly("CARD-1619 Linux runner stop routes")]
[ParallelLimiter<ProcessSpawnLimit>]
public class Card1619LinuxStopIntentTests
{
    [Test]
    public async Task Own_stop_preserves_SIGKILL_and_intent()
    {
        await using var f = await Fixture.StartAsync();
        var mismatch = await f.Runtime.KillGenerationAsync(f.Id, f.Generation.AddSeconds(1), TimeSpan.FromSeconds(5), default);
        mismatch.Killed.ShouldBeFalse();
        f.Child.HasExited.ShouldBeFalse();
        var stopped = await f.Runtime.KillAsync(f.Id, TimeSpan.FromSeconds(5), default, "CpuSpinKilled");
        stopped.ExitSignal.ShouldBe(9);
        stopped.ExitCode.ShouldBe(0);
        stopped.ExitReason.ShouldBe("CpuSpinKilled");
        AssertIssued(stopped.ExitStopIntent, f.Id, f.Generation);
    }

    [Test]
    public async Task Restart_recovers_requested_intent()
    {
        await using var f = await Fixture.StartAsync();
        var manifest = PtyHostManifest.TryLoad(f.ManifestPath)!;
        var planted = Request(f.Id, f.Generation, f.Child) with { Outcome = ProcessStopOutcome.Issued,
            Provenance = ProcessStopProvenance.LiveIssuer, Durable = true };
        await f.Runtime.DisposeAsync();
        f.Child.Kill();
        await f.Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        f.Host.Kill();
        await f.Host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        (manifest with { ExitCode = 0, ExitSignal = 9, ExitStopIntent = planted, ExitedAtUtc = DateTime.UtcNow }).SaveAtomic(f.ManifestPath);
        await using var recovered = f.NewRuntime();
        await recovered.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), default);
        recovered.Get(f.Id).ExitStopIntent!.Provenance.ShouldBe(ProcessStopProvenance.RecoveredUnverified);
        recovered.Get(f.Id).ExitSignal.ShouldBe(9);
    }

    [Test]
    public async Task Kill_all_records_each_owned_generation()
    {
        await using var a = await Fixture.StartAsync();
        var bId = Guid.NewGuid();
        var b = await a.LaunchAsync(bId);
        using var childB = Process.GetProcessById(b.Pid!.Value);
        using var hostB = Process.GetProcessById(b.HostPid!.Value);
        try
        {
            var rows = await a.Runtime.KillAllAsync(TimeSpan.FromSeconds(5), default);
            rows.Count.ShouldBe(2);
            foreach (var row in rows) { row.ExitSignal.ShouldBe(9); AssertIssued(row.ExitStopIntent, row.SessionId, a.Generation); }
            rows.Select(x => x.ExitStopIntent!.RequestId).Distinct().Count().ShouldBe(2);
        }
        finally
        {
            foreach (var owned in new[] { childB, hostB })
            { if (!owned.HasExited) owned.Kill(true); await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        }
    }

    [Test]
    public async Task Orphan_and_pending_kills_keep_identity()
    {
        await using var f = await Fixture.StartAsync();
        // The PID boundary used after orphan/pending sidecar authorization repeats start validation.
        f.Runtime.StopOwnedProcess(f.Child.Id, f.Child.StartTime.ToUniversalTime().AddSeconds(1), f.Id, f.Generation, ProcessStopTarget.Child);
        f.Child.HasExited.ShouldBeFalse();
        f.Runtime.StopOwnedProcess(f.Child.Id, f.Child.StartTime.ToUniversalTime(), f.Id, f.Generation, ProcessStopTarget.Child,
            LinuxProcessIdentity.TryRead(f.Child.Id));
        await f.Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        AssertIssued(f.Store.Snapshot(f.Id, f.Generation, 9), f.Id, f.Generation);
    }

    [Test]
    public async Task Reused_pid_generation_missing_identity_and_previous_boot_are_refused()
    {
        await using var f = await Fixture.StartAsync();
        var identity = LinuxProcessIdentity.TryRead(f.Child.Id);
        identity.ShouldNotBeNull();
        // Replay a stale generation against the same PID, and a matching tick from an old boot.
        foreach (var stale in new LinuxProcessIdentity?[] { identity with { StartTicks = identity.StartTicks + 1 },
                     identity with { BootId = Guid.NewGuid().ToString("D") }, null })
        {
            f.Runtime.StopOwnedProcess(f.Child.Id, f.Child.StartTime.ToUniversalTime(), f.Id, f.Generation,
                ProcessStopTarget.Child, stale);
            f.Child.HasExited.ShouldBeFalse("an unproven or reused PID must never be signalled");
            f.Store.Snapshot(f.Id, f.Generation, 9).ShouldBeNull();
        }
        LinuxProcessIdentity.TryRead(int.MaxValue).ShouldBeNull("gone/unreadable proc identity is not a PID guess");
    }

    [Test]
    public void Proc_stat_parser_handles_spaces_and_parentheses_in_comm()
    {
        var stat = "42 (name (with) spaces)) S " + string.Join(' ', Enumerable.Range(4, 19));
        LinuxProcessIdentity.TryParseStartTicks(stat, out var ticks).ShouldBeTrue();
        ticks.ShouldBe(22);
        LinuxProcessIdentity.TryParseStartTicks("42 (bad) S 1", out _).ShouldBeFalse();
        LinuxProcessIdentity.TryParseStartTicks("42 missing comm", out _).ShouldBeFalse();
    }

    [Test]
    public async Task Cross_process_recorded_identity_kills_pending_child()
    {
        await using var f = await Fixture.StartAsync();
        var psi = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("$p = Get-Process -Id " + f.Child.Id + "; $s = [IO.File]::ReadAllText('/proc/" + f.Child.Id + "/stat'); " +
            "$fields = $s.Substring($s.LastIndexOf(')') + 2).Split(' ', [StringSplitOptions]::RemoveEmptyEntries); " +
            "@{ start = $p.StartTime.ToUniversalTime().ToString('O'); identity = @{ startTicks = [long]$fields[19]; bootId = [IO.File]::ReadAllText('/proc/sys/kernel/random/boot_id').Trim() } } | ConvertTo-Json -Compress");
        using var helper = Process.Start(psi)!;
        var output = await helper.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        helper.ExitCode.ShouldBe(0);
        var recorded = JsonNode.Parse(output)!;
        var recordedStart = DateTime.Parse(recorded["start"]!.GetValue<string>()).ToUniversalTime();
        Console.WriteLine($"cross-process start delta us={(recordedStart - f.Child.StartTime.ToUniversalTime()).TotalMicroseconds}");
        var sidecar = new HerdrPaneSidecar { SessionId = f.Id, WorkspaceKey = "owned", WorkspaceId = "owned",
            TabId = "owned", PaneId = "owned", ChildPid = f.Child.Id, ChildStartedAtUtc = recordedStart,
            LaunchedAtUtc = recordedStart, Origin = HerdrPaneOrigins.Launched, AcceptedStartedAt = f.Generation, Cwd = f.Root };
        var json = JsonSerializer.SerializeToNode(sidecar, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        json["childLinuxIdentity"] = recorded["identity"]!.DeepClone();
        var path = HerdrPaneSidecar.PathFor(f.Root, f.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json.ToJsonString());
        var persisted = HerdrPaneSidecar.TryLoad(path)!;
        await using var pending = f.NewRuntime();
        pending.AdoptSessionForTests(SessionRunnerRuntime.RunnerSession.CreatePendingHerdr(HerdrSessionState.Pending(persisted),
            new SessionRunnerSettings { SessionLogPath = f.Root, CpuWatchdogEnabled = false },
            new SessionRunnerEventHub(), NullLogger.Instance, new SystemProcessLivenessProbe()));
        var result = await pending.KillAsync(f.Id, TimeSpan.FromSeconds(5), default);
        result.Status.ShouldBe("Exited", "cross-process identity must send the signal and observe child death");
        f.Child.HasExited.ShouldBeTrue("no signal sent / child alive");
        AssertIssued(pending.StopIntents.Snapshot(f.Id, f.Generation, 9), f.Id, f.Generation);
    }

    [Test]
    public async Task Custody_invocation_publishes_memory_before_helper_and_records_after()
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open(adopt: false);
        var binding = world.Binding;
        // The 100 ms product budget stays on the store clock. A frozen clock keeps a slow
        // fsync inside that budget, so publication order is not a wall-clock race.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 0, 0, 0, TimeSpan.Zero));
        var started = clock.GetTimestamp();
        using var store = new ProcessStopIntentStore(Path.Combine(world.Root, "intent"), clock: clock);
        world.Runtime.CustodyForTests.StopIntents = store;
        world.Recovery.BeforeKill = () => store.Snapshot(binding.Generation.SessionId, binding.Generation.AcceptedStartedAt)!
            .Outcome.ShouldBe(ProcessStopOutcome.Requested);
        var status = await world.Runtime.ReadCustodyAsync(binding, true, default);
        status.State.ShouldBe(VerificationCustodyState.Unknown);
        status.Receipt.ShouldBeNull();
        var intent = store.Snapshot(binding.Generation.SessionId, binding.Generation.AcceptedStartedAt, 9);
        intent.ShouldNotBeNull();
        intent.Target.ShouldBe(ProcessStopTarget.Custody);
        intent.Outcome.ShouldBe(ProcessStopOutcome.Issued);
        intent.CustodyContainer.ShouldBe(world.ContainerId.ToString("D"));
        (await store.LastRecord).ShouldBeTrue();
        clock.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromMilliseconds(100));
    }

    [Test]
    public async Task Unobserved_or_failed_kill_retains_stop_debt()
    {
        await using (var f = await Fixture.StartAsync())
        await using (var pending = f.NewRuntime())
        {
            var settings = new SessionRunnerSettings { SessionLogPath = f.Root, CpuWatchdogEnabled = false };
            var sidecar = new HerdrPaneSidecar { SessionId = f.Id, WorkspaceKey = "owned", WorkspaceId = "owned",
                TabId = "owned", PaneId = "owned", ChildPid = f.Child.Id,
                ChildStartedAtUtc = f.Child.StartTime.ToUniversalTime().AddSeconds(1),
                LaunchedAtUtc = f.Child.StartTime.ToUniversalTime(), Origin = HerdrPaneOrigins.Launched,
                AcceptedStartedAt = f.Generation, Cwd = f.Root };
            var sidecarPath = HerdrPaneSidecar.PathFor(f.Root, f.Id);
            sidecar.SaveAtomic(sidecarPath);
            pending.AdoptSessionForTests(SessionRunnerRuntime.RunnerSession.CreatePendingHerdr(HerdrSessionState.Pending(sidecar),
                settings, new SessionRunnerEventHub(), NullLogger.Instance, new SystemProcessLivenessProbe()));
            var requested = await pending.KillAsync(f.Id, TimeSpan.FromSeconds(5), default);
            requested.Status.ShouldBe("Starting", "an unobserved/refused PID stop must retain the pending owner");
            f.Child.HasExited.ShouldBeFalse("wrong creation identity must send nothing");
            File.Exists(sidecarPath).ShouldBeTrue("unobserved stop debt retains its sidecar");
            await f.Runtime.KillAsync(f.Id, TimeSpan.FromSeconds(5), default);
            await f.Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var observed = await pending.KillAsync(f.Id, TimeSpan.FromSeconds(5), default);
            observed.Status.ShouldBe("Exited", "only the later real observed death discharges the pending stop");
            File.Exists(sidecarPath).ShouldBeFalse();
        }
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open(adopt: false);
        using var store = new ProcessStopIntentStore(Path.Combine(world.Root, "intent"));
        world.Runtime.CustodyForTests.StopIntents = store;
        world.Recovery.Result = new(false, 13);
        world.Recovery.Pids = [42];
        var status = await world.Runtime.ReadCustodyAsync(world.Binding, true, default);
        status.State.ShouldBe(VerificationCustodyState.Unknown);
        status.Receipt.ShouldBeNull();
        status.Reason.ShouldBe("descendants_remain");
        store.Snapshot(world.Binding.Generation.SessionId, world.Binding.Generation.AcceptedStartedAt, 9)!
            .Outcome.ShouldBe(ProcessStopOutcome.Failed);
        File.Exists(world.Store.PathFor(world.Binding.ExecutionId, "accepted-receipt.json")).ShouldBeFalse();
    }

    [Test]
    public async Task Unwritable_record_directory_does_not_block_stop()
    {
        await using var f = await Fixture.StartAsync();
        f.Runtime.StopIntents = new("/proc/card1619-unwritable-" + f.Id.ToString("N"));
        f.Runtime.StopOwnedProcess(f.Child.Id, f.Child.StartTime.ToUniversalTime(), f.Id, f.Generation, ProcessStopTarget.Child,
            LinuxProcessIdentity.TryRead(f.Child.Id));
        await f.Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        (await f.Runtime.StopIntents.LastRecord).ShouldBeFalse();
        AssertIssued(f.Runtime.StopIntents.Snapshot(f.Id, f.Generation, 9), f.Id, f.Generation);
    }

    [Test]
    public async Task Blocked_record_write_still_signals_within_bound()
    {
        await using var f = await Fixture.StartAsync();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeTimeProvider();
        f.Runtime.StopIntents = new(Path.Combine(f.Root, "blocked"), (_, _) => { entered.TrySetResult(); return pending.Task; }, clock);
        try
        {
            var started = clock.GetTimestamp();
            var stop = Task.Run(() => f.Runtime.StopOwnedProcess(f.Child.Id, f.Child.StartTime.ToUniversalTime(), f.Id, f.Generation,
                ProcessStopTarget.Child, LinuxProcessIdentity.TryRead(f.Child.Id)));
            // The signal returns while the writer is still blocked. The 100 ms bound is the
            // store clock; wall time under load is not that bound.
            (await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5)))).ShouldBe(stop);
            await stop;
            clock.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromMilliseconds(100));
            await f.Child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            pending.Task.IsCompleted.ShouldBeFalse();
            clock.Advance(TimeSpan.FromMilliseconds(100));
            (await f.Runtime.StopIntents.LastRecord.WaitAsync(TimeSpan.FromSeconds(1))).ShouldBeFalse();
            pending.Task.IsCompleted.ShouldBeFalse();
            AssertIssued(f.Runtime.StopIntents.Snapshot(f.Id, f.Generation, 9), f.Id, f.Generation);
        }
        finally { pending.TrySetResult(false); }
    }

    // CARD-1621 D-1: the Herdr P8 pid-kill arm refuses an unproven Linux identity.
    [Test]
    public Task Herdr_P8_kill_without_recorded_identity_is_refused() =>
        AssertHerdrP8KillRefusedAsync(_ => null);

    [Test]
    public Task Herdr_P8_kill_with_changed_start_ticks_is_refused() =>
        AssertHerdrP8KillRefusedAsync(pid => LinuxProcessIdentity.TryRead(pid) is { } live
            ? live with { StartTicks = live.StartTicks + 1 }
            : throw new InvalidOperationException("live child identity unreadable"));

    // CARD-1621 A-1: a pre-CARD-1619 sidecar has no identity; adoption that proves the child records it.
    [Test]
    public async Task Legacy_herdr_sidecar_records_identity_on_adoption_and_its_P8_kill_succeeds()
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var root = Path.Combine(Path.GetTempPath(), "card1621-herdr-legacy-" + Guid.NewGuid().ToString("N"));
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 0.02, CpuWatchdogEnabled = false };
        var client = new HerdrClient(new HerdrSettings { Enabled = true, Session = fake.Session, SocketPath = fake.EndpointPath });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.WorkspaceCreateAsync(root, "card1621-legacy", cts.Token);
        var pane = fake.Workspaces[0].Tabs[0].Panes[0];
        using var dummy = TestShell.StartDummy();
        try
        {
            fake.SetPaneProcessInfo(pane.PaneId, shellPid: 1, (dummy.Id, TestShell.ShellName));
            var launched = DateTime.UtcNow;
            var sessionId = Guid.NewGuid();
            var legacy = new HerdrPaneSidecar { SessionId = sessionId, WorkspaceKey = "none", WorkspaceId = pane.WorkspaceId,
                TabId = pane.TabId, PaneId = pane.PaneId, ChildPid = dummy.Id, ShellPid = 1, LaunchedAtUtc = launched,
                Origin = HerdrPaneOrigins.Launched, Cwd = root, UpdatedAtUtc = launched };
            // Written as a pre-CARD-1619 file: the identity fields are absent, not null.
            var json = JsonSerializer.SerializeToNode(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
            json.Remove("childLinuxIdentity").ShouldBeTrue();
            json.Remove("childStartedAtUtc").ShouldBeTrue();
            var path = HerdrPaneSidecar.PathFor(root, sessionId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json.ToJsonString());
            File.ReadAllText(path).ShouldNotContain("childLinuxIdentity");

            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance,
                client, new SystemProcessLivenessProbe());
            await runtime.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), default);
            runtime.Get(sessionId).Status.ShouldBe("Running");
            var live = LinuxProcessIdentity.TryRead(dummy.Id);
            live.ShouldNotBeNull();
            HerdrPaneSidecar.TryLoad(path)!.ChildLinuxIdentity.ShouldBe(live, "a proven adoption upgrades the legacy sidecar");

            // P8: a foreign foreground process makes the stop a pid kill of our child.
            fake.SetPaneProcessInfo(pane.PaneId, shellPid: 1, (dummy.Id, TestShell.ShellName), (99999, "pwsh"));
            await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(5), default);
            dummy.WaitForExit(5_000).ShouldBeTrue("the recorded identity authorizes the kill of the proven child");
        }
        finally
        {
            if (!dummy.HasExited) dummy.Kill(true);
            await dummy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // CARD-1621 D-1: any failed check while recording a legacy identity changes nothing. The re-list
    // or probe fault must not escape adoption: the session is Running, nothing is recorded, P8 refuses.
    [Test]
    [Arguments("null-result")]
    [Arguments("malformed-result")]
    [Arguments("api-error")]
    [Arguments("probe-throws")]
    public async Task Legacy_herdr_identity_fault_leaves_sidecar_unchanged_and_adoption_running(string fault)
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var root = Path.Combine(Path.GetTempPath(), "card1621-herdr-fault-" + Guid.NewGuid().ToString("N"));
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 0.02, CpuWatchdogEnabled = false };
        var client = new HerdrClient(new HerdrSettings { Enabled = true, Session = fake.Session, SocketPath = fake.EndpointPath });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.WorkspaceCreateAsync(root, "card1621-fault", cts.Token);
        var pane = fake.Workspaces[0].Tabs[0].Panes[0];
        using var dummy = TestShell.StartDummy();
        try
        {
            fake.SetPaneProcessInfo(pane.PaneId, shellPid: 1, (dummy.Id, TestShell.ShellName));
            var launched = DateTime.UtcNow;
            var sessionId = Guid.NewGuid();
            var legacy = new HerdrPaneSidecar { SessionId = sessionId, WorkspaceKey = "none", WorkspaceId = pane.WorkspaceId,
                TabId = pane.TabId, PaneId = pane.PaneId, ChildPid = dummy.Id, ShellPid = 1, LaunchedAtUtc = launched,
                Origin = HerdrPaneOrigins.Launched, Cwd = root, UpdatedAtUtc = launched };
            var json = JsonSerializer.SerializeToNode(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
            json.Remove("childLinuxIdentity").ShouldBeTrue();
            json.Remove("childStartedAtUtc").ShouldBeTrue();
            var path = HerdrPaneSidecar.PathFor(root, sessionId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json.ToJsonString());
            var original = File.ReadAllText(path);

            // The bar's pane.process_info is call 1; the identity step's re-list is call 2.
            var processInfoCalls = 0;
            fake.TransformResult = (method, result) =>
            {
                if (method != "pane.process_info") return result;
                var call = Interlocked.Increment(ref processInfoCalls);
                if (call == 1 && fault == "api-error") fake.FailMethod("pane.process_info", "pane_not_found");
                return call != 2 ? result : fault switch
                {
                    "null-result" => "null",
                    "malformed-result" => "\"not-a-process-info\"",
                    _ => result,
                };
            };
            IProcessLivenessProbe probe = fault == "probe-throws"
                ? new ThrowingProbe(dummy.Id) : new SystemProcessLivenessProbe();

            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance,
                client, new SystemProcessLivenessProbe());
            await runtime.AdoptOrphanedHostsAsync(probe, cts.Token);
            runtime.Get(sessionId).Status.ShouldBe("Running", "a failed identity check never stops adoption");
            if (fault != "probe-throws")
                fake.Requests.Count(r => r.GetProperty("method").GetString() == "pane.process_info")
                    .ShouldBeGreaterThanOrEqualTo(2, "the fault reached the re-list call");
            File.ReadAllText(path).ShouldBe(original, "a failed identity check leaves the sidecar unchanged");
            HerdrPaneSidecar.TryLoad(path)!.ChildLinuxIdentity.ShouldBeNull();

            // P8: a foreign foreground process makes the stop a pid kill, which the missing identity refuses.
            fake.TransformResult = null;
            fake.SetPaneProcessInfo(pane.PaneId, shellPid: 1, (dummy.Id, TestShell.ShellName), (99999, "pwsh"));
            await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(2), cts.Token);
            dummy.WaitForExit(500).ShouldBeFalse("an unrecorded identity never authorizes the pid kill");
            fake.Requests.Any(r => r.GetProperty("method").GetString() == "pane.close").ShouldBeFalse();
        }
        finally
        {
            if (!dummy.HasExited) dummy.Kill(true);
            await dummy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class ThrowingProbe(int faultedPid) : IProcessLivenessProbe
    {
        private readonly SystemProcessLivenessProbe _inner = new();
        public bool IsAlive(int pid, DateTime startedAt) =>
            pid == faultedPid ? throw new InvalidOperationException("probe fault") : _inner.IsAlive(pid, startedAt);
        public string? TryGetProcessName(int pid) => _inner.TryGetProcessName(pid);
        public DateTime? TryGetStartTimeUtc(int pid) => _inner.TryGetStartTimeUtc(pid);
    }

    private static async Task AssertHerdrP8KillRefusedAsync(Func<int, LinuxProcessIdentity?> recorded)
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var root = Path.Combine(Path.GetTempPath(), "card1621-herdr-p8-" + Guid.NewGuid().ToString("N"));
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 0.02 };
        var client = new HerdrClient(new HerdrSettings { Enabled = true, Session = fake.Session, SocketPath = fake.EndpointPath });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.WorkspaceCreateAsync(root, "card1621-p8", cts.Token);
        var pane = fake.Workspaces[0].Tabs[0].Panes[0];
        using var dummy = TestShell.StartDummy();
        try
        {
            // A foreign foreground process sends KillAsync down the P8 kill-our-child-by-pid arm.
            fake.SetPaneProcessInfo(pane.PaneId, shellPid: 1, (dummy.Id, TestShell.ShellName), (99999, "pwsh"));
            var launched = DateTime.UtcNow;
            var sidecar = new HerdrPaneSidecar { SessionId = Guid.NewGuid(), WorkspaceKey = "none", WorkspaceId = pane.WorkspaceId,
                TabId = pane.TabId, PaneId = pane.PaneId, ChildPid = dummy.Id, ChildLinuxIdentity = recorded(dummy.Id),
                ShellPid = 1, LaunchedAtUtc = launched, Cwd = root, UpdatedAtUtc = launched };
            var path = HerdrPaneSidecar.PathFor(root, sidecar.SessionId);
            sidecar.SaveAtomic(path);
            var child = new HerdrPaneChild(client, settings, NullLogger.Instance, () => [], new SystemProcessLivenessProbe());
            string? reason = null;
            child.Exited += exit => reason = exit.Reason;
            await child.AttachExistingAsync(sidecar, cts.Token);

            (await child.KillAsync(cts.Token)).ShouldBeFalse("an unproven Linux identity never authorizes the pid kill");
            dummy.WaitForExit(500).ShouldBeFalse("the refused child must stay alive");
            File.Exists(path).ShouldBeTrue("a refused stop keeps ownership and its sidecar");
            reason.ShouldBeNull("a refused stop raises no exit");
            fake.Requests.Any(r => r.GetProperty("method").GetString() == "pane.close").ShouldBeFalse();
        }
        finally
        {
            if (!dummy.HasExited) dummy.Kill(true);
            await dummy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void AssertIssued(ProcessStopIntentDto? intent, Guid id, DateTime generation)
    {
        intent.ShouldNotBeNull();
        intent.SessionId.ShouldBe(id);
        intent.AcceptedStartedAt.ShouldBe(generation);
        intent.AttemptedSignal.ShouldBe(9);
        intent.Outcome.ShouldBe(ProcessStopOutcome.Issued);
        intent.Provenance.ShouldBe(ProcessStopProvenance.LiveIssuer);
    }
    private static ProcessStopIntentDto Request(Guid id, DateTime generation, Process child) => new() {
        SessionId = id, AcceptedStartedAt = generation, RequestId = Guid.NewGuid(), IssuerBootId = Guid.NewGuid(),
        HostInstanceId = Guid.NewGuid(), TargetPid = child.Id, TargetStartedAtUtc = child.StartTime.ToUniversalTime(),
        AttemptedSignal = 9, Target = ProcessStopTarget.Child, Path = ProcessStopPath.ProcessTree };

    private sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "card1619-runner-stop-" + Guid.NewGuid().ToString("N"));
        public Guid Id { get; } = Guid.NewGuid();
        public DateTime Generation { get; } = SessionGeneration.Normalize(DateTime.UtcNow);
        public SessionRunnerRuntime Runtime { get; private set; } = null!;
        public ProcessStopIntentStore Store { get; private set; } = null!;
        public Process Child { get; private set; } = null!;
        public Process Host { get; private set; } = null!;
        public string ManifestPath => PtyHostManifest.PathFor(Path.Combine(Root, "pty-hosts", "manifests"), Id);
        public SessionRunnerRuntime NewRuntime() => new(Options.Create(new SessionRunnerSettings {
            SessionLogPath = Root, CpuWatchdogEnabled = false, PtyHostLingerHours = 0.01 }), NullLogger<SessionRunnerRuntime>.Instance);
        public static async Task<Fixture> StartAsync()
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.ProcessSpawn, "card1619-runner-stop-readiness");
            var f = new Fixture();
            try
            {
                Directory.CreateDirectory(f.Root);
                f.Runtime = f.NewRuntime();
                f.Runtime.StopIntents = f.Store = new(Path.Combine(f.Root, "stop-intents"));
                var dto = await f.LaunchAsync(f.Id);
                f.Child = Process.GetProcessById(dto.Pid!.Value);
                f.Host = Process.GetProcessById(dto.HostPid!.Value);
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        public async Task<RunnerSessionDto> LaunchAsync(Guid id)
        {
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var dto = await Runtime.StartAsync(new(id, "/bin/sh", ["-c", "printf 'ready\\n'; read line"],
                new Dictionary<string, string>(), Root, 80, 24, AcceptedStartedAt: Generation), ct.Token);
            while (!Runtime.GetBuffer(id).Buffer.Contains("ready")) await Task.Delay(10, ct.Token);
            return dto;
        }
        public async ValueTask DisposeAsync()
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "card1619-runner-stop-owned-join");
            // Keep the host connected while it reaps its child. Join the owned
            // handles directly so a delayed pool continuation cannot lose the race
            // with the teardown deadline after the process has already exited.
            try { Join(Child, "child"); }
            finally
            {
                try { Join(Host, "host"); }
                finally { if (Runtime is not null) await Runtime.DisposeAsync(); }
            }
            if (Runtime is not null) await Runtime.StopIntents.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            if (Store is not null) { Store.Dispose(); await Store.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(5)); }
            if (Directory.Exists(Root)) Directory.Delete(Root, true);

            static void Join(Process? owned, string role)
            {
                if (owned is null) return;
                using (owned)
                {
                    if (!owned.HasExited) owned.Kill(true);
                    owned.WaitForExit(5_000).ShouldBeTrue($"the owned {role} must exit");
                }
            }
        }
    }
}
