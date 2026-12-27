using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.PtyHost;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;
using Antiphon.TestSupport;

namespace Antiphon.PtyHost.Tests;

/// <summary>
/// CARD-0604 D-17 (Cut B), V-30. The Linux custody backend against the REAL root-owned cgroup
/// and the real helpers, inside the persistent runner (CP-17's <c>linux-custody</c> shard).
///
/// <para>Windows-executing tests can say what the seam does with a fake
/// (<c>LinuxCgroupContainmentTests</c>), what the runner admits
/// (<c>RunnerCustodyLedgerBackendTests</c>) and what a receipt may claim
/// (<c>CustodyReceiptBackendTests</c>). None of them can say whether a double-forked,
/// <c>setsid</c>'d, reparented descendant is still inside the container, whether
/// <c>--no-new-privs</c> actually makes <c>sudo</c> inert for the tracked tree, or whether the
/// kill helper empties it. Those are kernel behaviours, and CARD-0598 asked for them to be
/// measured rather than asserted. That is why a Linux image run is still not a custody receipt
/// until this shard has executed.</para>
///
/// <para>Every method needs the entrypoint-prepared custody root and the two root-owned helpers,
/// so everything else skips. A skip here is not a pass: CP-17 requires each method to have
/// executed.</para>
/// </summary>
[NativeLinuxOnly("The linux-cgroup-v1 backend executes on Linux only.")]
[Category("Integration")]
[Category("Slow")]
[NotInParallel("LinuxCustody")]
[ParallelLimiter<ProcessSpawnLimit>]
public class LinuxCgroupCustodyTests
{
    private const string EnterHelper = LinuxCgroupContainment.EnterHelper;
    private const string KillHelper = LinuxCgroupContainment.KillHelper;
    private const string CustodyRootName = LinuxCgroupContainment.CustodyRootName;

    // Only ends a test whose receipt never comes. How long an emptied tree takes on a loaded host proves nothing.
    private static readonly TimeSpan ReceiptPatience = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The container the child must not be able to leave has to exist before any of this is
    /// worth measuring. Skipping is the only honest answer off the runner; it is never a pass.
    /// </summary>
    private static void RequireLinuxCustody()
    {
        if (!OperatingSystem.IsLinux())
            throw new SkipTestException("The linux-cgroup-v1 backend executes on Linux only.");
        if (!File.Exists(EnterHelper) || !File.Exists(KillHelper))
            throw new SkipTestException("Requires the root-owned custody helpers (session-testing image).");
        if (!Directory.Exists(CustodyRoot()))
            throw new SkipTestException("Requires the delegated custody root at " + CustodyRoot() + ".");
    }

    // V-30 (a): the child of a tracked launch is inside the tree before it runs, and the pid the
    // host recorded as the tracked root is the pid the container itself reports.
    [Test]
    public async Task Tracked_launch_places_child_in_tree()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var launched = await world.LaunchAsync("echo placed-marker", world.HoldLine());
        launched.ChildPid.ShouldBeGreaterThan(0);

        var pids = await world.WaitForTreeAsync(atLeast: 1);
        pids.ShouldContain(launched.ChildPid,
            "the shim writes its own pid before it execs, so the spawned pid is the tracked root");
        var tracking = world.Store.ReadRecord<CustodyRoot>(world.Binding, "tracking.json");
        tracking.ShouldNotBeNull();
        tracking!.Pid.ShouldBe(launched.ChildPid);
        var trackedStart = Process.GetProcessById(launched.ChildPid).StartTime.ToUniversalTime();
        Math.Abs((tracking.StartTimeUtc - trackedStart).TotalSeconds).ShouldBeLessThan(2);
        var manifest = world.Store.ReadRecord<PtyHostManifest>(world.Binding, "running-manifest.json");
        manifest.ShouldNotBeNull();
        manifest!.ChildPid.ShouldBe(launched.ChildPid);
        foreach (var members in ActiveHierarchyMembers(tracking.ContainerId))
            members.ShouldContain(launched.ChildPid);
        // The seam reads the same file the container owns, not a process-name census.
        world.Containment.ReadActive().Count.ShouldBeGreaterThanOrEqualTo(1u);
        (await world.CustodyAsync()).State.ShouldBe(VerificationCustodyState.Tracking);
    }

    // V-30 (b): the escape CARD-0598 named. A double fork plus setsid leaves the process group,
    // the session and the parent behind; cgroup membership is inherited at fork and cannot be
    // dropped, so the descendant is still in the tree.
    [Test]
    public async Task Double_fork_and_setsid_stay_in_tree()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var daemonPidFile = Path.Combine(world.Scratch, "daemon.pid");
        var nonceFile = Path.Combine(world.Scratch, "daemon.nonce");
        await world.LaunchAsync(
            world.DetachedHold(daemonPidFile, nonceFile),
            world.WaitForNonce(nonceFile),
            world.HoldLine());

        var daemonPid = await WaitForPidFileAsync(daemonPidFile);
        SessionIdOf(daemonPid).ShouldBe(daemonPid, "setsid must actually have made it a session leader");

        var pids = await world.WaitForTreeAsync(atLeast: 2);
        pids.ShouldContain(daemonPid,
            "a descendant that left the session and the process group is still inside the cgroup");
        SessionIdOf(world.RootPid).ShouldNotBe(daemonPid,
            "the descendant really is outside the tracked root's session");
    }

    // V-30 (c): the root's own exit is not the container's. Until the seal empties the tree there
    // is no receipt, and nothing infers one from "the process we launched has gone".
    [Test]
    public async Task Root_exit_with_live_descendants_is_draining_until_seal()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var daemonPidFile = Path.Combine(world.Scratch, "daemon.pid");
        var nonceFile = Path.Combine(world.Scratch, "daemon.nonce");
        await world.LaunchAsync(
            world.DetachedHold(daemonPidFile, nonceFile),
            world.WaitForNonce(nonceFile),
            "exit 0");

        var daemonPid = await WaitForPidFileAsync(daemonPidFile);
        await world.WaitForRootExitAsync();
        (await world.ReadTreeAsync()).ShouldContain(daemonPid,
            "the root exited and its orphan is still contained");

        File.Exists(world.StorePath("producer-seal.json")).ShouldBeFalse();
        File.Exists(world.StorePath("producer-receipt.json")).ShouldBeFalse();

        var ordinary = await world.CustodyAsync(seal: false);
        ordinary.State.ShouldBe(VerificationCustodyState.Draining);
        ordinary.Receipt.ShouldBeNull();
        Directory.Exists("/proc/" + daemonPid).ShouldBeTrue();
        File.Exists(world.StorePath("producer-seal.json")).ShouldBeFalse();

        var again = await world.CustodyAsync(seal: false);
        again.State.ShouldBe(VerificationCustodyState.Draining);
        again.Receipt.ShouldBeNull();
        Directory.Exists("/proc/" + daemonPid).ShouldBeTrue();

        var released = await world.CustodyAsync(seal: true);
        released.State.ShouldBe(VerificationCustodyState.Exited);
        released.Receipt.ShouldNotBeNull();
        var receipt = world.Validate(released);
        receipt.ActiveProcesses.ShouldBe(0u);
        receipt.TerminationSucceeded.ShouldBe(true);
        Directory.Exists("/proc/" + daemonPid).ShouldBeFalse();
    }

    [Test]
    public async Task C2060_Preexec_placement_identifies_the_first_root()
    {
        RequireLinuxCustody();
        if (File.Exists("/sys/fs/cgroup/cgroup.controllers") ||
            !Directory.Exists(Path.Combine("/sys/fs/cgroup/freezer", CustodyRootName, CurrentNamespace())))
            throw new SkipTestException("Requires the delegated v1 pids and freezer hierarchies.");

        await using var world = await CustodyWorld.StartAsync();
        var marker = Path.Combine(world.Scratch, "root-identity");
        var daemonPidFile = Path.Combine(world.Scratch, "daemon.pid");
        var nonce = Guid.NewGuid().ToString("N");
        var daemonNonce = Path.Combine(world.Scratch, nonce);
        var held = new TaskCompletionSource<(int Pid, int Parent, Guid Boot, ulong Ticks)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HostSession originalHost = world.Host.Session;
        originalHost.BeforeLinuxPlacementGoForTests = async (pid, parent, boot, ticks, ct) =>
        {
            held.SetResult((pid, parent, boot, ticks));
            await go.Task.WaitAsync(ct);
        };

        var payloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = new FileSystemWatcher(world.Scratch, Path.GetFileName(marker));
        watch.Created += (_, _) => payloadStarted.TrySetResult();
        watch.Renamed += (_, _) => payloadStarted.TrySetResult();
        watch.EnableRaisingEvents = true;
        if (File.Exists(marker))
            payloadStarted.TrySetResult();

        var launch = world.LaunchAsync(
            world.DetachedHold(daemonPidFile, daemonNonce),
            "IFS= read -r stat </proc/self/stat || exit 21",
            "IFS= read -r boot </proc/sys/kernel/random/boot_id || exit 22",
            "set -- ${stat##*) }",
            "(set -C; printf '%s %s %s %s\\n' \"$$\" \"$2\" \"$boot\" \"${20}\" > \"" + marker + ".tmp\") || exit 23",
            "mv \"" + marker + ".tmp\" \"" + marker + "\"",
            world.WaitForNonce(daemonNonce),
            "exit 0");
        (int Pid, int Parent, Guid Boot, ulong Ticks) proof;
        try
        {
            if (File.Exists(marker))
                payloadStarted.TrySetResult();
            using var boundaryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var first = await Task.WhenAny(held.Task, payloadStarted.Task).WaitAsync(boundaryTimeout.Token);
            first.ShouldBe(held.Task, "validated hold reached before first payload marker");
            proof = await held.Task;
            File.Exists(marker).ShouldBeFalse("a held shim has executed no payload instructions");
            proof.Parent.ShouldBe(Environment.ProcessId);

            var tracking = world.Store.ReadRecord<CustodyRoot>(world.Binding, "tracking.json")!;
            var host = world.Store.ReadRecord<VerificationHostIdentity>(world.Binding, "host-identity.json")!;
            tracking.Pid.ShouldBe(proof.Pid);
            tracking.ContainerId.ShouldBe(host.ContainerId);
            var hierarchies = ActiveHierarchyMembers(host.ContainerId).ToArray();
            hierarchies.Length.ShouldBe(2);
            foreach (var members in hierarchies)
                members.ShouldBe(new[] { proof.Pid });
        }
        finally
        {
            go.TrySetResult();
            await launch;
            originalHost.BeforeLinuxPlacementGoForTests = null;
        }

        using var payloadTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await payloadStarted.Task.WaitAsync(payloadTimeout.Token);
        var parts = (await LiveFixtureText.ReadWithRetryAsync(marker, cancellationToken: payloadTimeout.Token)).Trim().Split(' ');
        (int.Parse(parts[0]), int.Parse(parts[1]), Guid.Parse(parts[2]), ulong.Parse(parts[3]))
            .ShouldBe(proof, "the original generation survives exec");
        (await launch).ChildPid.ShouldBe(proof.Pid);
        var daemon = await WaitForPidFileAsync(daemonPidFile);
        await world.WaitForRootExitAsync();
        (await LiveFixtureText.ReadPublishedAsync(daemonNonce)).Trim().ShouldBe("ready");
        SessionIdOf(daemon).ShouldBe(daemon);
        var draining = await world.CustodyAsync();
        draining.State.ShouldBe(VerificationCustodyState.Draining);
        draining.Receipt.ShouldBeNull();
        File.Exists(world.StorePath("producer-seal.json")).ShouldBeFalse();
        var track = world.Store.ReadRecord<CustodyRoot>(world.Binding, "tracking.json")!;
        var manifest = world.Store.ReadRecord<PtyHostManifest>(world.Binding, "running-manifest.json")!;
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(world.StorePath("linux-placement.json")));
        var placement = document.RootElement;
        placement.GetProperty("revision").GetInt32().ShouldBe(2);
        placement.GetProperty("pid").GetInt32().ShouldBe(proof.Pid);
        placement.GetProperty("bootId").GetGuid().ShouldBe(proof.Boot);
        placement.GetProperty("startTicks").GetUInt64().ShouldBe(proof.Ticks);
        placement.GetProperty("namespaceId").GetGuid().ShouldBe(Guid.Parse(CurrentNamespace()));
        placement.GetProperty("containerId").GetGuid().ShouldBe(track.ContainerId);
        placement.GetProperty("controllerMask").GetUInt32().ShouldBe(3u);
        placement.GetProperty("startTimeUtc").GetDateTime().ShouldBe(track.StartTimeUtc);
        manifest.ChildStartTimeUtc.ShouldBe(track.StartTimeUtc);
        manifest.ChildPid.ShouldBe(proof.Pid);
        track.LinuxBootId.ShouldBe(proof.Boot);
        track.LinuxStartTicks.ShouldBe(proof.Ticks);

        await File.WriteAllTextAsync(world.ReleasePath, "release");
        using var receiptTimeout = new CancellationTokenSource(ReceiptPatience);
        VerificationCustodyStatus final;
        do
        {
            final = await world.CustodyAsync();
            if (final.Receipt is null)
                await Task.Delay(100, receiptTimeout.Token);
        } while (final.Receipt is null);
        var receipt = world.Validate(final);
        receipt.ActiveProcesses.ShouldBe(0u);
        receipt.OutputDrained.ShouldBeTrue();
        receipt.TerminationSucceeded.ShouldBeNull();
        receipt.TerminationError.ShouldBeNull();
        Directory.Exists("/proc/" + daemon).ShouldBeFalse();
        (await world.CustodyAsync()).Receipt.ShouldBe(final.Receipt);
    }

    [Test]
    public async Task PipeHangupWinsBeforeGo()
    {
        RequireLinuxCustody();
        if (File.Exists("/sys/fs/cgroup/cgroup.controllers"))
            throw new SkipTestException("Requires the delegated v1 pids and freezer hierarchies.");

        await using var world = await CustodyWorld.StartAsync();
        HostSession originalHost = world.Host.Session;
        var held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledAt = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        originalHost.BeforeLinuxPlacementGoForTests = async (pid, _, _, _, ct) =>
        {
            held.SetResult(pid);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                canceledAt.SetResult(Stopwatch.GetTimestamp());
                throw;
            }
        };

        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = new NamedPipeClientStream(".", world.Host.Options.PipeName,
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(bound.Token);
        await PtyHostFraming.WriteAsync(pipe, new HelloMessage(PtyHostProtocol.Version), bound.Token);
        var hello = (await PtyHostFraming.ReadAsync(pipe, bound.Token)).ShouldBeOfType<HelloAckMessage>();
        hello.Features.ShouldNotBeNull();
        hello.Features!.ShouldContain(LinuxPlacementLaunch.Feature);
        var marker = Path.Combine(world.Scratch, "started");
        var launch = world.Spec(world.Binding, "echo started > \"" + marker + "\"");
        await PtyHostFraming.WriteAsync(pipe, launch, bound.Token);
        var pid = await held.Task.WaitAsync(bound.Token);
        var tracked = world.Store.ReadRecord<CustodyRoot>(world.Binding, "tracking.json")!;
        tracked.Pid.ShouldBe(pid);
        var hierarchies = ActiveHierarchyMembers(tracked.ContainerId).ToArray();
        hierarchies.Length.ShouldBe(2);
        foreach (var members in hierarchies)
            members.ShouldBe(new[] { pid });
        File.Exists(marker).ShouldBeFalse();

        await pipe.DisposeAsync();
        var observed = await canceledAt.Task.WaitAsync(bound.Token);
        // Timer resolution can round the placement cutoff down. Require a distinct
        // pre-cutoff observation so an expired placement cannot satisfy the test.
        Stopwatch.GetElapsedTime(observed, launch.LinuxPlacementDeadline!.Value)
            .ShouldBeGreaterThan(TimeSpan.FromMilliseconds(10));
        await world.WaitForRootExitAsync();
        foreach (var members in ActiveHierarchyMembers(tracked.ContainerId))
            members.ShouldBeEmpty();
        var ordinary = await originalHost.GetCustodyAsync(world.Binding, false, bound.Token);
        ordinary.State.ShouldBe(VerificationCustodyState.Unknown);
        ordinary.Receipt.ShouldBeNull();
        File.Exists(marker).ShouldBeFalse();
        File.Exists(world.StorePath("linux-placement.json")).ShouldBeFalse();
    }

    [Test]
    public async Task C1614_Natural_descendant_exit_finalizes_without_release()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var daemonPidFile = Path.Combine(world.Scratch, "daemon.pid");
        var nonceFile = Path.Combine(world.Scratch, "daemon.nonce");
        await world.LaunchAsync(
            world.DetachedHold(daemonPidFile, nonceFile),
            world.WaitForNonce(nonceFile),
            "exit 0");
        var daemonPid = await WaitForPidFileAsync(daemonPidFile);
        await world.WaitForRootExitAsync();

        var whileAlive = await world.CustodyAsync(seal: false);
        whileAlive.Receipt.ShouldBeNull();
        whileAlive.State.ShouldNotBe(VerificationCustodyState.Exited);
        Directory.Exists("/proc/" + daemonPid).ShouldBeTrue();
        File.Exists(world.StorePath("producer-seal.json")).ShouldBeFalse();

        await File.WriteAllTextAsync(world.ReleasePath, "release");
        using var timeout = new CancellationTokenSource(ReceiptPatience);
        VerificationCustodyStatus final;
        do
        {
            final = await world.CustodyAsync(seal: false);
            if (final.Receipt is null)
                await Task.Delay(100, timeout.Token);
        } while (final.Receipt is null);
        var receipt = world.Validate(final);
        receipt.ActiveProcesses.ShouldBe(0u);
        receipt.TerminationSucceeded.ShouldBeNull();
        Directory.Exists("/proc/" + daemonPid).ShouldBeFalse();
    }

    [Test]
    public async Task C1614_Root_exit_retains_observer_past_linger()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync(TimeSpan.FromMilliseconds(400));
        var daemonPidFile = Path.Combine(world.Scratch, "daemon.pid");
        var nonceFile = Path.Combine(world.Scratch, "daemon.nonce");
        await world.LaunchAsync(
            world.DetachedHold(daemonPidFile, nonceFile),
            world.WaitForNonce(nonceFile),
            "exit 0");
        var daemonPid = await WaitForPidFileAsync(daemonPidFile);
        await world.WaitForRootExitAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        world.Host.Session.ExitRequested.IsCompleted.ShouldBeFalse();
        Directory.Exists("/proc/" + daemonPid).ShouldBeTrue();
        File.Exists(world.StorePath("producer-receipt.json")).ShouldBeFalse();
        File.Exists(world.StorePath("linux-release-disposition.json")).ShouldBeFalse();
    }

    [Test]
    public async Task C1614_Missing_tree_never_finalizes_naturally()
    {
        RequireLinuxCustody();
        if (!File.Exists("/run/antiphon-custody/namespace"))
            throw new SkipTestException("Requires the entrypoint namespace marker.");
        await using var world = await CustodyWorld.StartAsync();
        // CARD-1930: the execution tree is root-owned and uid 1654 cannot rmdir it, and neither
        // allow-listed helper removes an execution tree (D-10 retains it through receipt
        // creation). So the fault is owned by this fixture instead: from the first post-exit
        // ordinary read, the REAL production reader is aimed at a never-created execution tree
        // in the same live namespace, a genuinely absent kernel path. Placement and kill keep
        // the real tracked tree.
        var containment = new MissingTreeContainment(world);
        world.Host.Session.UseContainmentForTests(containment);
        HostCustodyJournal.BeforeOrdinaryAccountingForTests.Value = () =>
        {
            if (world.Store.ReadRecord<CustodyRoot>(world.Binding, "tracking.json") is not null)
                containment.Missing = true;
            return Task.CompletedTask;
        };
        try
        {
            await world.LaunchAsync("echo missing-tree-payload");
            await world.WaitForRootExitAsync();
            var tracked = world.Store.ReadRecord<CustodyRoot>(world.Binding, "tracking.json")!;
            containment.ContainerId.ShouldBe(tracked.ContainerId);
            var ns = Guid.ParseExact(CurrentNamespace(), "D");
            var trackedTree = Path.GetDirectoryName(LinuxCgroupContainment.ExecutionProcsPath(ns, tracked.ContainerId))!;
            var missingTree = Path.GetDirectoryName(LinuxCgroupContainment.ExecutionProcsPath(ns, containment.MissingId))!;

            var status = await world.CustodyAsync(seal: false);
            containment.Missing.ShouldBeTrue("the ordinary post-exit accounting read must have run");
            containment.MissingReads.ShouldBeGreaterThan(0);
            // Without a placement record (CARD-2060) a fabricated zero would also end Unknown, so
            // the state alone cannot tell; the real reader itself must refuse the absent tree.
            containment.MissingPopulations.ShouldBe(0, "a missing tree must never read as a population");
            containment.MissingReadFailures.ShouldBeGreaterThan(0);
            Directory.Exists(missingTree).ShouldBeFalse();
            Directory.Exists(trackedTree).ShouldBeTrue("the real tracked tree is retained, never removed");
            status.State.ShouldBe(VerificationCustodyState.Unknown);
            status.Receipt.ShouldBeNull();
            containment.Terminations.ShouldBe(0);
            File.Exists(world.StorePath("producer-receipt.json")).ShouldBeFalse();
            File.Exists(world.StorePath("linux-release-disposition.json")).ShouldBeFalse();
            world.Host.Session.ExitRequested.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            HostCustodyJournal.BeforeOrdinaryAccountingForTests.Value = null;
        }
    }

    [Test]
    public async Task C1614_Failed_tracking_explicit_release_terminates_without_receipt()
    {
        RequireLinuxCustody();
        if (!File.Exists("/run/antiphon-custody/namespace"))
            throw new SkipTestException("Requires the entrypoint namespace marker.");
        var ttl = TimeSpan.FromMilliseconds(400);
        var files = new TrackingRefusal();
        await using var world = await CustodyWorld.StartAsync(ttl, files);
        try
        {
            var reply = await world.Host.Session.LaunchAsync(
                world.Spec(world.Binding, "sleep 600"), CancellationToken.None);
            reply.ShouldBeOfType<ErrorMessage>();
            files.Failures.ShouldBeGreaterThan(0);
            File.Exists(world.StorePath("native-start-intent.json")).ShouldBeTrue();
            File.Exists(world.StorePath("tracking.json")).ShouldBeFalse();

            world.Store.WriteRecord(world.Binding, "runner-seal.json", new CustodyStamp(3, DateTime.UtcNow));
            // The host writes the release record only while it answers an explicit request, and only when it then
            // found the tree empty. On a loaded host the refused launch's helper may not have made the tree yet: a
            // missing tree is unknown, never empty, and the caller has to ask again.
            // The payload outlives this wait: only a kill that worked can empty the tree in time.
            var waited = Stopwatch.StartNew();
            while (true)
            {
                var status = await world.CustodyAsync(seal: true);
                status.Receipt.ShouldBeNull();
                status.State.ShouldBe(VerificationCustodyState.Unknown);
                if (File.Exists(world.StorePath("linux-release-disposition.json"))) break;
                waited.Elapsed.ShouldBeLessThan(ReceiptPatience, status.Reason);
                await Task.Delay(100);
            }
            File.Exists(world.StorePath("producer-receipt.json")).ShouldBeFalse();

            var done = await Task.WhenAny(world.Host.RunTask, Task.Delay(ttl + TimeSpan.FromSeconds(2)));
            done.ShouldBe(world.Host.RunTask);
            await world.Host.RunTask;
        }
        finally
        {
            try
            {
                if (files.Child is { HasExited: false })
                    files.Child.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            files.Child?.Dispose();
            KillOwnedContainer(world);
        }
    }

    // V-30 (d): the seal is what terminates on Linux, and the zero it reports is read back out of
    // the tree afterwards rather than assumed from the helper's exit code.
    [Test]
    public async Task Seal_terminates_and_observes_zero()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        await world.LaunchAsync("echo still-running", world.HoldLine());
        var pids = await world.WaitForTreeAsync(atLeast: 1);

        var status = await world.CustodyAsync(seal: true);
        status.State.ShouldBe(VerificationCustodyState.Exited);
        var receipt = world.Validate(status);
        receipt.ActiveProcesses.ShouldBe(0u);
        receipt.OutputDrained.ShouldBeTrue();
        receipt.ObservationMethod.ShouldBe(VerificationCustodyBackends.CgroupProcsEmpty);
        receipt.TerminationSucceeded.ShouldBe(true);
        (await world.ReadTreeAsync()).ShouldBeEmpty();
        foreach (var pid in pids)
            Directory.Exists("/proc/" + pid).ShouldBeFalse("pid " + pid + " survived the seal");
    }

    // V-30 (e): the containment is one the tracked tree cannot undo. --no-new-privs makes every
    // setuid binary inert for the whole descendant tree, so the child cannot reach the helpers,
    // and the root-owned procs files refuse its writes.
    [Test]
    public async Task Child_cannot_sudo_or_move_cgroup()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var report = Path.Combine(world.Scratch, "escape.txt");
        var root = CustodyRoot();
        await world.LaunchAsync(
            "sudo -n true > /dev/null 2>&1; echo sudo=$? >> \"" + report + "\"",
            "sudo -n " + EnterHelper + " --probe > /dev/null 2>&1; echo shim=$? >> \"" + report + "\"",
            "echo $$ > \"" + root + "/cgroup.procs\" 2>/dev/null; echo root=$? >> \"" + report + "\"",
            "echo $$ > /sys/fs/cgroup/cgroup.procs 2>/dev/null; echo unified=$? >> \"" + report + "\"",
            "echo done >> \"" + report + "\"",
            world.HoldLine());

        var lines = await WaitForLineAsync(report, "done");
        Outcome(lines, "sudo").ShouldNotBe(0, "no_new_privs must make sudo inert inside the tree");
        Outcome(lines, "shim").ShouldNotBe(0, "the child must not be able to re-enter the shim");
        Outcome(lines, "root").ShouldNotBe(0, "the custody root's procs file is root-owned");
        Outcome(lines, "unified").ShouldNotBe(0, "the child must not be able to move itself out");
        // It is still where it was put, having failed to leave.
        (await world.ReadTreeAsync()).ShouldNotBeEmpty();
    }

    // V-30 (f) / R-12: a host that disappears before it sealed produces no receipt, and no later
    // reader invents one. Unknown is a real answer; a fabricated Exited is the failure mode
    // CARD-0598 exists to prevent.
    [Test]
    public async Task Lost_host_leaves_unknown_not_receipt()
    {
        RequireLinuxCustody();
        var world = await CustodyWorld.StartAsync();
        try
        {
            await world.LaunchAsync("echo tracked", world.HoldLine());
            await world.WaitForTreeAsync(atLeast: 1);
            File.Exists(world.StorePath("tracking.json")).ShouldBeTrue();

            await world.Host.DisposeAsync();
            File.Exists(world.StorePath("producer-receipt.json"))
                .ShouldBeFalse("a lost host never leaves terminal evidence");
            File.Exists(world.StorePath("producer-seal.json")).ShouldBeFalse();
            File.Exists(world.StorePath("linux-release-disposition.json")).ShouldBeFalse();

            // A second host over the same store cannot answer for an execution it never launched.
            await using var successor = HostHarness.Start(o => o with
            {
                PtyBackend = "inbox",
                CustodyStoreRoot = world.Host.Options.CustodyStoreRoot,
                CustodyBackend = VerificationCustodyBackends.LinuxCgroup,
            });
            (await Should.ThrowAsync<VerificationCustodyException>(
                () => successor.Session.GetCustodyAsync(world.Binding, CancellationToken.None))).Code
                .ShouldBe("verification_custody_identity_mismatch");
            File.Exists(world.StorePath("producer-receipt.json")).ShouldBeFalse();
            File.Exists(world.StorePath("accepted-receipt.json")).ShouldBeFalse();
        }
        finally { await world.DisposeAsync(); }
    }

    // G-37: the host performs exactly the execution the runner reserved for it. A binding from
    // another session generation is refused before any placement, so no cgroup is created and no
    // start intent is recorded for it.
    [Test]
    public async Task Generation_mismatch_is_refused()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var now = DateTime.UtcNow;
        var foreign = world.Binding with
        {
            ExecutionId = Guid.NewGuid(),
            Generation = new(Guid.NewGuid(), new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc)),
        };
        world.Store.Reserve(foreign);
        world.Store.WriteRecord(foreign, "runner-start-intent.json", new CustodyStamp(1, DateTime.UtcNow));

        (await world.Host.Session.LaunchAsync(world.Spec(foreign, "true"), CancellationToken.None))
            .ShouldBeOfType<ErrorMessage>();
        File.Exists(world.StorePath("native-start-intent.json", foreign)).ShouldBeFalse();
        Directory.Exists(Path.Combine(CustodyRoot(), CurrentNamespace(), foreign.ExecutionId.ToString("D"))).ShouldBeFalse(
            "a refused binding must never reach the placement shim");
    }

    // The runner retries a custody read it did not get an answer to. The second seal must return
    // the same durable document, not run the kill helper again against a tree that is now gone.
    [Test]
    public async Task Second_seal_is_idempotent()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        await world.LaunchAsync("echo idempotent-marker", world.HoldLine());
        await world.WaitForTreeAsync(atLeast: 1);

        var first = await world.CustodyAsync(seal: true);
        first.State.ShouldBe(VerificationCustodyState.Exited);
        first.Receipt.ShouldNotBeNull();

        var second = await world.CustodyAsync(seal: true);
        second.State.ShouldBe(VerificationCustodyState.Exited);
        second.Receipt.ShouldBe(first.Receipt, "a re-read returns the stored bytes, not a new observation");
        world.Validate(second).ObservedAtUtc.ShouldBe(world.Validate(first).ObservedAtUtc);
    }

    // P-2 / NP-35. Candidate image only: a live member, then the installed enter helper
    // and the installed drain function. This standing runner must not execute it.
    [Test]
    public async Task C1614_Populated_tree_refuses_entry_and_drain_success()
    {
        RequireLinuxCustody();
        await using var world = await CustodyWorld.StartAsync();
        var launched = await world.LaunchAsync("echo hold-marker", world.HoldLine());
        // CARD-1932: two members means the root and one of its `sleep 0.1` children, so the sample
        // always holds a transient that exits on its own during the one-second drain below.
        var members = await world.WaitForTreeAsync(atLeast: 2);
        members.ShouldContain(launched.ChildPid);
        // Identity is pid plus kernel start ticks, captured now, so a failure names every sampled
        // member and a reused pid can never stand in for the tracked root.
        var sampled = members.ToDictionary(pid => pid, StartTicksOf);
        var rootStart = sampled[launched.ChildPid];
        rootStart.ShouldNotBeNull("the tracked root was a live member when the tree was sampled");
        var procs = LinuxCgroupContainment.ExecutionProcsPath(
            Guid.ParseExact(CurrentNamespace(), "D"), world.Containment.ContainerId);
        new FileInfo(procs).Length.ShouldBe(0L, "a live cgroup.procs seq_file reports size zero");
        File.ReadAllText(procs).ShouldContain(launched.ChildPid.ToString());
        var marker = Path.Combine(world.Scratch, "second-payload");
        var enter = await SpawnAsync(LinuxCgroupContainment.SudoExe, "-n", EnterHelper,
            world.Containment.ContainerId.ToString("D"), "--", "/bin/sh", "-c",
            "printf second > \"" + marker + "\"");
        var drain = await SpawnAsync("/bin/bash", "-c",
            "source /usr/local/lib/antiphon-custody-common.sh; custody_drain \"$1\" 1",
            "bash", procs);
        // CARD-1932: the sample holds the root and its HoldLine `sleep 0.1` children, which exit
        // on their own inside the drain window. What must hold is the tracked root, the same
        // process throughout, and a fresh read of the owned tree that still contains it.
        var rootAfter = StartTicksOf(launched.ChildPid);
        var fresh = await world.ReadTreeAsync();
        var fates = string.Join(", ", sampled.Select(m =>
            m.Key + (m.Key == launched.ChildPid ? "(root)" : "") + " start=" + (m.Value?.ToString() ?? "gone")
            + " now=" + (StartTicksOf(m.Key)?.ToString() ?? "gone")));
        var markerWritten = File.Exists(marker);
        enter.Code.ShouldNotBe(0);
        enter.Text.ShouldContain("CustodyTreeNotEmpty");
        markerWritten.ShouldBeFalse();
        drain.Code.ShouldBe(1, "custody_drain returns 1 only for a tree still populated after its bound");
        rootAfter.ShouldBe(rootStart,
            "the tracked root must be the same live process after the entry and drain checks; sampled " + fates);
        fresh.ShouldContain(launched.ChildPid,
            "a fresh read of the owned tree must still hold the tracked root; fresh [" + string.Join(", ", fresh)
            + "], sampled " + fates);

        // Field 22 of /proc/<pid>/stat (starttime), parsed after the comm field; null once gone.
        static ulong? StartTicksOf(int pid)
        {
            string stat;
            try { stat = File.ReadAllText("/proc/" + pid + "/stat"); }
            catch (IOException)
            {
                // Not found, or ESRCH from a process that exited mid-read: either way it is gone.
                return null;
            }

            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // After comm: state(0) ... starttime(19).
            return ulong.Parse(fields[19]);
        }
    }

    // --- helpers -------------------------------------------------------------------------

    private readonly record struct Spawned(int Code, string Text);

    private static async Task<Spawned> SpawnAsync(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException(file);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new System.TimeoutException(file);
        }

        return new Spawned(process.ExitCode, (await stdout) + (await stderr));
    }

    private static string CustodyRoot() => File.Exists("/sys/fs/cgroup/cgroup.controllers")
        ? "/sys/fs/cgroup/" + CustodyRootName
        : "/sys/fs/cgroup/pids/" + CustodyRootName;

    private static void KillOwnedContainer(CustodyWorld world)
    {
        var host = world.Store.ReadRecord<VerificationHostIdentity>(world.Binding, "host-identity.json");
        if (host is null || host.ContainerId == Guid.Empty)
            return;
        try
        {
            using var kill = Process.Start(new ProcessStartInfo(LinuxCgroupContainment.SudoExe)
            {
                ArgumentList = { "-n", KillHelper, host.ContainerId.ToString("D") },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            kill?.WaitForExit(10_000);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // The fixture dispose reports a tree this helper could not start against.
        }
    }

    /// <summary>Fails the tracking.json commit after the child exists, and keeps that pid.</summary>
    private sealed class TrackingRefusal : IVerificationCustodyFiles
    {
        private readonly VerificationCustodyFiles _files = new();
        public int Failures { get; private set; }
        public Process? Child { get; private set; }
        public byte[]? Read(string path) => _files.Read(path);
        public void CommitImmutable(string path, byte[] bytes)
        {
            if (Path.GetFileName(path) == "tracking.json")
            {
                var root = JsonSerializer.Deserialize<CustodyRoot>(bytes,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Child = Process.GetProcessById(root.Pid);
                Failures++;
                throw new IOException("Injected tracking persistence refusal");
            }

            _files.CommitImmutable(path, bytes);
        }
    }

    private static string CurrentNamespace()
    {
        var text = File.ReadAllText("/run/antiphon-custody/namespace").Trim();
        if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty)
            throw new IOException("verification_custody_tree_unreadable");
        return id.ToString("D");
    }

    private static async Task<int> WaitForPidFileAsync(string path)
    {
        var text = await LiveFixtureText.WaitForTextAsync(path,
            static value => value.EndsWith('\n') && int.TryParse(value, out var pid) && pid > 0,
            TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(100));
        return int.Parse(text);
    }

    private static async Task<string[]> WaitForLineAsync(string path, string sentinel)
    {
        var text = await LiveFixtureText.WaitForTextAsync(path,
            value => LiveFixtureText.SplitLines(value).Any(line => line.Trim() == sentinel),
            TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100));
        return LiveFixtureText.SplitLines(text);
    }

    private static int Outcome(string[] lines, string key)
    {
        var line = lines.LastOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("the payload reported no '" + key + "' outcome");
        return int.Parse(line[(key.Length + 1)..].Trim());
    }

    private static IEnumerable<int[]> ActiveHierarchyMembers(Guid containerId, bool allowMissing = false)
    {
        var id = containerId.ToString("D");
        var roots = File.Exists("/sys/fs/cgroup/cgroup.controllers")
            ? new[] { "/sys/fs/cgroup/" + CustodyRootName }
            : new[]
            {
                "/sys/fs/cgroup/pids/" + CustodyRootName,
                "/sys/fs/cgroup/freezer/" + CustodyRootName,
            };
        foreach (var root in roots)
        {
            var procs = Path.Combine(root, CurrentNamespace(), id, "tree", "cgroup.procs");
            if (allowMissing && !File.Exists(procs))
            {
                yield return [];
                continue;
            }
            yield return File.ReadAllLines(procs)
                .Where(line => line.Length != 0)
                .Select(int.Parse)
                .ToArray();
        }
    }

    /// <summary>Session id from /proc/&lt;pid&gt;/stat, parsed after the comm field's closing paren.</summary>
    private static int SessionIdOf(int pid)
    {
        var stat = File.ReadAllText("/proc/" + pid + "/stat");
        var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // After comm: state(0) ppid(1) pgrp(2) session(3).
        return int.Parse(fields[3]);
    }

    /// <summary>
    /// CARD-1930: the real Linux containment over the host's own container id, whose accounting
    /// read can be switched to the real reader over a never-created execution tree in the same
    /// namespace. Nothing here fabricates a population or an exception.
    /// </summary>
    private sealed class MissingTreeContainment(CustodyWorld world) : IPtyCustodyContainment
    {
        private LinuxCgroupContainment? _tracked;
        public Guid MissingId { get; } = Guid.NewGuid();
        public volatile bool Missing;
        public int MissingReads;
        /// <summary>Reads of the absent tree that failed closed, as D-10 requires.</summary>
        public int MissingReadFailures;
        /// <summary>Reads of the absent tree that returned a population (missing-as-zero).</summary>
        public int MissingPopulations;
        public int Terminations;

        // host-identity.json is written when the journal is created, before the runner places.
        private LinuxCgroupContainment Tracked => _tracked ??= new LinuxCgroupContainment(
            world.Store.ReadRecord<VerificationHostIdentity>(world.Binding, "host-identity.json")?.ContainerId
            ?? throw new InvalidOperationException("The host has not recorded host-identity.json."));

        public Guid ContainerId => Tracked.ContainerId;

        public PtyStopCallback? StopSignal
        {
            get => Tracked.StopSignal;
            set => Tracked.StopSignal = value;
        }

        public PtyTrackedLaunch Place(PtyTrackedLaunch launch) => Tracked.Place(launch);

        public PtyCustodyPopulation ReadActive()
        {
            if (!Missing)
                return Tracked.ReadActive();
            Interlocked.Increment(ref MissingReads);
            try
            {
                var population = new LinuxCgroupContainment(MissingId).ReadActive();
                Interlocked.Increment(ref MissingPopulations);
                return population;
            }
            catch (IOException)
            {
                Interlocked.Increment(ref MissingReadFailures);
                throw;
            }
        }

        public PtyTerminationObservation Terminate()
        {
            Interlocked.Increment(ref Terminations);
            return Tracked.Terminate();
        }
    }

    /// <summary>One tracked execution against the real helpers, with its own store and snapshot.</summary>
    private sealed class CustodyWorld : IAsyncDisposable
    {
        private CustodyWorld(HostHarness host, VerificationCustodyStore store,
            VerificationExecutionBinding binding, string scratch)
        {
            Host = host;
            Store = store;
            Binding = binding;
            Scratch = scratch;
        }

        public HostHarness Host { get; }
        public VerificationCustodyStore Store { get; }
        public VerificationExecutionBinding Binding { get; }
        public string Scratch { get; }
        public string ReleasePath => Path.Combine(Scratch, "release");
        public int RootPid { get; private set; }

        /// <summary>Hold at most 10s, or until <see cref="ReleasePath"/> appears.</summary>
        public string HoldLine() =>
            "i=0; while [ ! -f \"" + ReleasePath + "\" ] && [ \"$i\" -lt 100 ]; do i=$((i+1)); sleep 0.1; done";

        /// <summary>setsid child redirects stdio, then publishes its pid and a nonce, then holds.</summary>
        public string DetachedHold(string pidFile, string nonceFile) =>
            "setsid sh -c 'exec </dev/null >/dev/null 2>&1; echo $$ > \"" + pidFile + "\"; echo ready > \"" + nonceFile + "\"; " + HoldLine() + "' &";

        public string WaitForNonce(string nonceFile) =>
            "j=0; while [ ! -f \"" + nonceFile + "\" ] && [ \"$j\" -lt 100 ]; do j=$((j+1)); sleep 0.1; done";

        private Guid? _trackedContainerId;

        // CARD-1929: tracking.json is immutable once committed, so the first id read through the
        // valid binding is kept. A body that loses the host (its TempDir, and the store with it, is
        // deleted) and opens a successor store at that root invalidates this binding; cleanup must
        // still find and drain the tree it owns instead of re-reading through the dead identity.
        private Guid? TrackedContainerId => _trackedContainerId
            ??= Store.ReadRecord<CustodyRoot>(Binding, "tracking.json")?.ContainerId
                ?? Store.ReadRecord<VerificationHostIdentity>(Binding, "host-identity.json")?.ContainerId;

        public IPtyCustodyContainment Containment => new LinuxCgroupContainment(
            TrackedContainerId ?? throw new InvalidOperationException("The host has not recorded tracking.json."));

        public static Task<CustodyWorld> StartAsync(TimeSpan? linger = null,
            IVerificationCustodyFiles? files = null)
        {
            // The Linux lane spawns through Porta, so the pty backend name here is only the
            // pseudoconsole; the containment is the cgroup, stated separately and independently.
            var host = HostHarness.Start(o => o with
            {
                PtyBackend = "inbox",
                CustodyStoreRoot = Path.Combine(Path.GetDirectoryName(o.ManifestDir)!, "custody"),
                CustodyBackend = VerificationCustodyBackends.LinuxCgroup,
                LingerTtl = linger ?? o.LingerTtl,
            }, files);
            var store = new VerificationCustodyStore(host.Options.CustodyStoreRoot!, files: files);
            var snapshot = Path.Combine(host.TempDir, "snapshot");
            var scratch = Path.Combine(host.TempDir, "scratch");
            Directory.CreateDirectory(snapshot);
            Directory.CreateDirectory(scratch);
            var now = DateTime.UtcNow;
            var binding = new VerificationExecutionBinding(Guid.NewGuid(),
                new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 40)),
                new(host.SessionId, new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc)),
                new(host.TempDir, Path.Combine(host.TempDir, ".git"), snapshot,
                    Path.Combine(host.TempDir, ".git", "worktrees", "snapshot"), "feat/linux-custody", Guid.NewGuid()),
                VerificationCustodyBackends.LinuxCgroup, RunnerStoreId: store.StoreId);
            store.Reserve(binding);
            store.WriteRecord(binding, "runner-start-intent.json", new CustodyStamp(1, DateTime.UtcNow));
            return Task.FromResult(new CustodyWorld(host, store, binding, scratch));
        }

        /// <summary>A tracked launch of a temp shell script; the shim is prepended by the seam.</summary>
        public LaunchMessage Spec(VerificationExecutionBinding binding, params string[] lines)
        {
            var script = Path.Combine(Scratch, "payload-" + Guid.NewGuid().ToString("N") + ".sh");
            File.WriteAllText(script, "#!/bin/sh\nset -u\n" + string.Join('\n', lines) + "\n");
            return new LaunchMessage("/bin/sh", [script], new Dictionary<string, string>(),
                binding.Creation.WorktreePath, 120, 30, MemoryLimitMb: 0, TranscriptEnabled: false,
                Host.AnsiLogPath, AcceptedStartedAt: SessionGeneration.Normalize(DateTime.UtcNow))
            {
                VerificationBinding = binding,
                RunnerStoreId = Store.StoreId,
                LinuxPlacementDeadline = LinuxPlacementLaunch.Stamp(Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp()),
            };
        }

        public async Task<LaunchedMessage> LaunchAsync(params string[] lines)
        {
            var reply = await Host.Session.LaunchAsync(Spec(Binding, lines), CancellationToken.None);
            // A failed reply can still leave a tracked native attempt to join.
            RootPid = Host.Session.GetStatus().ChildPid ?? 0;
            _ = TrackedContainerId;
            var launched = reply.ShouldBeOfType<LaunchedMessage>();
            RootPid = launched.ChildPid;
            return launched;
        }

        public Task<VerificationCustodyStatus> CustodyAsync(bool seal = false) =>
            Host.Session.GetCustodyAsync(Binding, seal, CancellationToken.None);

        public string StorePath(string file, VerificationExecutionBinding? binding = null) =>
            Store.PathFor((binding ?? Binding).ExecutionId, file);

        public VerificationCustodyReceipt Validate(VerificationCustodyStatus status) =>
            new VerificationCustodyStore(Store.Root, Store.StoreId)
                .ValidateReceipt(status.Receipt!, Binding, status.Host!);

        public Task<IReadOnlyList<int>> ReadTreeAsync()
        {
            var id = TrackedContainerId ?? throw new InvalidOperationException("The host has not recorded tracking.json.");
            var procs = LinuxCgroupContainment.ExecutionProcsPath(Guid.ParseExact(CurrentNamespace(), "D"), id);
            if (!File.Exists(procs)) return Task.FromResult<IReadOnlyList<int>>([]);
            return Task.FromResult<IReadOnlyList<int>>(File.ReadAllLines(procs)
                .Where(line => line.Length != 0).Select(int.Parse).ToArray());
        }

        public async Task<IReadOnlyList<int>> WaitForTreeAsync(int atLeast)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            IReadOnlyList<int> pids = [];
            while (DateTime.UtcNow < deadline)
            {
                pids = await ReadTreeAsync();
                if (pids.Count >= atLeast) return pids;
                await Task.Delay(100);
            }

            throw new System.TimeoutException("the tree held " + pids.Count + " pids, expected at least " + atLeast);
        }

        public async Task WaitForRootExitAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (Host.Session.Status == PtyHostStatus.Exited) return;
                await Task.Delay(100);
            }

            throw new System.TimeoutException("the tracked root never exited");
        }

        public async ValueTask DisposeAsync()
        {
            try { File.WriteAllText(ReleasePath, "release"); }
            catch (IOException) { }

            var released = await WaitUntilGoneAsync(TimeSpan.FromSeconds(10));
            if (!released)
            {
                try
                {
                    var containerId = TrackedContainerId;
                    if (containerId is not null)
                    {
                        using var kill = Process.Start(new ProcessStartInfo(LinuxCgroupContainment.SudoExe)
                        {
                            ArgumentList = { "-n", KillHelper, containerId.Value.ToString("D") },
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                        });
                        kill?.WaitForExit(10_000);
                    }
                }
                catch (InvalidOperationException)
                {
                    throw;
                }
                catch
                {
                    // The watchdog below reports a tree the helper could not start against.
                }

                released = await WaitUntilGoneAsync(TimeSpan.FromSeconds(10));
            }

            try { await Host.DisposeAsync(); }
            catch (ObjectDisposedException) { }

            if (!released)
                throw new InvalidOperationException("custody fixture residue survived the 10s watchdog");
        }

        private async Task<bool> WaitUntilGoneAsync(TimeSpan bound)
        {
            var container = TrackedContainerId;
            if (RootPid <= 0 && container is null)
                return true;
            var deadline = DateTime.UtcNow + bound;
            while (DateTime.UtcNow < deadline)
            {
                var rootGone = RootPid <= 0 || !Directory.Exists("/proc/" + RootPid);
                var treeEmpty = container is null || ActiveHierarchyMembers(container.Value, allowMissing: true)
                    .All(members => members.Length == 0);

                if (rootGone && treeEmpty)
                    return true;
                await Task.Delay(100);
            }

            return false;
        }
    }
}
