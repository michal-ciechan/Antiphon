using System.Diagnostics;
using System.Text.Json;
using Antiphon.GitInProcess;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

// CARD-2682/1404: provisional CARD-1722 real Git floor. Measure the first five ordinary runs.
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
public sealed class C2682WarmRetentionTests
{
    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public void C2843_The_native_table_reports_an_existing_mount_without_touching_it()
    {
        Directory.Exists("/proc/self").ShouldBeTrue();
        WorktreeMounts mounts = WorktreeMounts.Read("/");
        mounts.Refusal("/proc").ShouldStartWith("no_follow_mount: /proc");
        mounts.Refusal("/proc-sibling").ShouldBeNull();
        WorktreeMounts.Read("/proc/self/missing-parent").Refusal("/proc/self/missing-parent/slot")
            .ShouldBe("no_follow_mount_unknown: /proc/self/missing-parent/slot");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: proves nothing on Windows until it trims, retires and removes there")]
    public async Task C2843_Terminal_recovery_reads_once_after_reservation(CancellationToken ct)
    {
        using var world = new World();
        var request = world.A;
        var lease = await world.Lease(ct, request: request);
        var terminal = new TerminalSlotRelease(Peer.RunnerId, Peer.StoreId, lease.SlotId, lease.Generation,
            TaskA, 1, Guid.NewGuid(), request.PreparationId, BranchA, lease.Path);
        var pool = world.Pool;
        pool.PhaseCut = phase =>
        {
            if (phase == "releasing") throw new OperationCanceledException();
        };
        await Should.ThrowAsync<OperationCanceledException>(() =>
            pool.ReleaseTerminalAsync(terminal, _ => false, _ => Task.CompletedTask, ct));

        var reserved = false;
        pool.PhaseCut = phase => reserved |= phase == "releasing";
        var mount = lease.Path + "/" + Bin;
        var reads = new List<bool>();
        pool.ReadMounts = () =>
        {
            reads.Add(reserved);
            return [mount];
        };
        var answer = await pool.ReleaseTerminalAsync(terminal, _ => false, _ => Task.CompletedTask, ct);

        answer.Outcome.ShouldBe("quarantined");
        File.ReadAllText(mount).ShouldBe("x");
        pool.Ledger().QuarantinedDirectories.Single().Reason.ShouldContain(mount);
        reads.ShouldBe(new[] { true });
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2843_Idle_retirement_keeps_the_mounted_generation(CancellationToken ct)
    {
        using var world = new World(capacity: 1);
        var pool = world.Pool;
        pool.Settings.ScheduledExecute = true;
        var active = await pool.LeaseAsync(world.A, ct);
        var idle = await world.Lease(ct, request: world.B);
        (await world.Settle(idle, ct, settled: false, task: TaskB)).ShouldBe("released");
        var mount = idle.Path + "/" + Bin;
        pool.ReadMounts = () => [mount];
        world.Scratch.Clock.Advance(TimeSpan.FromHours(pool.Settings.IdleRetireHours + 1));

        await pool.MaintainAsync(ct);

        File.ReadAllText(mount).ShouldBe("x");
        var state = pool.Ledger();
        state.QuarantinedDirectories.Single().Reason.ShouldContain(mount);
        state.Slot(idle.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Retired);
        state.Slot(active.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Leased);
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2843_Late_mount_on_a_candidate_stops_the_clean_before_the_first_unlink(CancellationToken ct)
    {
        using var world = new World();
        var pool = world.Pool;
        var a = await pool.LeaseAsync(world.A, ct);
        Plant(a.Path, "a.log");
        Plant(a.Path, "nested/output");
        var arrived = false;
        pool.ReadMounts = () => [];
        pool.PhaseCut = phase => arrived |= phase == "before-clean";
        pool.ReadMountId = (fd, name) => arrived && name == "nested"
            ? ulong.MaxValue : TempSweepNative.MountId(fd, name);

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");

        arrived.ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.Single().Error.ShouldContain("mount_boundary: nested");
        File.ReadAllText(a.Path + "/a.log").ShouldBe("x");
        File.ReadAllText(a.Path + "/nested/output").ShouldBe("x");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: proves nothing on Windows until it trims, retires and removes there")]
    public async Task C2843_Automatic_cleanup_preserves_a_newly_mounted_quarantine(CancellationToken ct)
    {
        using var world = new World();
        var pool = world.Pool;
        pool.Settings.LingerRetries = 0;
        pool.Settings.AutoReleaseVerifiedQuarantines = true;
        var a = await pool.LeaseAsync(world.A, ct);
        world.Scratch.Processes.Holders = _ => [new(1234, "fixture", "cwd")];
        (await pool.ReleaseAsync(new(a.SlotId, a.Generation, TaskA, TaskSettled: true), ct)).Outcome.ShouldBe("quarantined");
        world.Scratch.Processes.Holders = _ => [];
        Plant(a.Path, "nested/output");
        var mount = a.Path + "/nested";
        pool.ReadMounts = () => [mount];

        await pool.MaintainAsync(ct);

        File.ReadAllText(mount + "/output").ShouldBe("x");
        var row = pool.Ledger().QuarantinedDirectories.Single();
        row.IsOpen.ShouldBeTrue();
        row.Outcome.ShouldContain("no_follow_mount: " + mount);
        row.AutoRemovalStarted.ShouldBeFalse();
    }

    private const long Residual = 211_527_139_328;
    private const long Q = 39_681_665_914;
    private const long Share = 9_546_970_745;
    private const long NoQ = 11_751_507_740;
    private const string Bin = "src/P/bin/Debug/a";
    private const string Obj = "src/P/obj/a";
    private const string Report = ".antiphon/checkpoints/r/report.json";
    private const string First = "client/node_modules/@esbuild/linux-x64/bin/esbuild";
    private const string Second = "client/node_modules/esbuild/bin/esbuild";
    private static readonly WorkspaceSlotRecipient Peer = new("runner-a", Guid.Parse("11111111-1111-1111-1111-111111111111"));

    private sealed class World : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly long _ready;
        internal readonly C0824SlotScratch Scratch = Create("bin");
        internal readonly RunnerWorkspaceService Service;
        internal readonly RunnerWorkspaceSlotPool Pool;
        internal FakeDisk Disk => Scratch.Disk;
        internal WorkspaceSlotLeaseRequest A => Scratch.RequestA() with { Recipient = Peer };
        internal WorkspaceSlotLeaseRequest B => Scratch.RequestB() with { Recipient = Peer };
        internal RunnerWorkspaceSlotExecutor Executor() => new(() => Service, Peer.RunnerId, null, Scratch.Clock);

        internal World(int capacity = 10, IWorkspaceSlotFence? fence = null)
        {
            Scratch.GitTrace = Scratch.Root + "/git-events";
            Service = Scratch.Service();
            Disk.Physical = new PhysicalWorkspaceSlotDiskProbe();
            var settings = Settings(s =>
            {
                s.PoolDiskBudgetGiB = 200;
                s.SlotBytesEstimateGiB = 3;
                s.Headroom = capacity == 1 ? 0 : 4;
                s.MaxOverflowSlots = capacity == 1 ? 1 : 4;
                s.ScheduledExecute = s.AutoReleaseVerifiedQuarantines = false;
            });
            Pool = new RunnerWorkspaceSlotPool(Service, settings, capacity, Scratch.Clock, Scratch.FileSystem,
                Scratch.Processes, Disk, fence: fence);
            Service.SlotPool = Pool;
            _ready = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            var end = Stopwatch.GetTimestamp();
            var starts = 0;
            var gitSeconds = 0d;
            if (File.Exists(Scratch.GitTrace))
            {
                foreach (var line in File.ReadLines(Scratch.GitTrace))
                {
                    if (line.Contains("\"event\":\"version\"")) starts++;
                    if (!line.Contains("\"event\":\"exit\"")) continue;
                    using var entry = JsonDocument.Parse(line);
                    if (entry.RootElement.TryGetProperty("t_abs", out var duration)) gitSeconds += duration.GetDouble();
                }
            }
            var cleanup = Stopwatch.GetTimestamp();
            Pool.Dispose();
            Scratch.Dispose();
            Console.WriteLine("Git starts including helpers=" + starts + " nestedSeconds=" + gitSeconds +
                " setup=" + Stopwatch.GetElapsedTime(_start, _ready) + " body=" + Stopwatch.GetElapsedTime(_ready, end) +
                " cleanup=" + Stopwatch.GetElapsedTime(cleanup));
        }

        internal void Seed(Action<WorkspaceSlotLedgerState> edit)
        {
            using var ledger = new RunnerWorkspaceSlotLedger(Pool.LedgerRoot);
            var state = Pool.Ledger();
            edit(state);
            ledger.Write(state);
        }

        internal string Occupy(int first, int count = 1)
        {
            Seed(state =>
            {
                foreach (var number in Enumerable.Range(first, count))
                {
                    var id = "ws-" + number.ToString("D2");
                    state.Slots.Add(new() { Number = number, Id = id, Path = Scratch.Slot(id),
                        TaskId = Guid.NewGuid(), State = WorkspaceSlotStates.Leased });
                }
            });
            return Scratch.Slot("ws-" + first.ToString("D2"));
        }

        internal string Quarantine(long hint = Q, long measured = Q, int number = 90)
        {
            var id = "ws-" + number;
            var path = Scratch.Slot(id);
            Plant(path, "kept");
            Seed(state => state.QuarantinedDirectories.Add(new() { SlotId = id, DirectoryGeneration = 1,
                Path = path, Bytes = hint, DirId = id }));
            Disk.Bytes[path] = measured;
            return path;
        }

        internal async Task<WorkspaceSlotLease> Lease(CancellationToken ct, long bytes = NoQ + 1,
            WorkspaceSlotLeaseRequest? request = null)
        {
            var lease = await Pool.LeaseAsync(request ?? A, ct);
            Disk.Bytes[lease.Path] = bytes;
            Plant(lease.Path, Bin);
            return lease;
        }

        internal async Task<string> Settle(WorkspaceSlotLease lease, CancellationToken ct,
            bool settled = true, Guid? task = null) =>
            (await Pool.ReleaseAsync(new(lease.SlotId, lease.Generation, task ?? TaskA, settled), ct)).Outcome;

        internal async Task<WorkspaceSlotLease> Warm(CancellationToken ct)
        {
            var lease = await Lease(ct);
            (await Settle(lease, ct, settled: false)).ShouldBe("released");
            Free(lease, "warm");
            Present(lease.Path, Bin);
            return lease;
        }

        internal WorkspaceSlotRecord Free(WorkspaceSlotLease lease, string kind)
        {
            var slot = Pool.Ledger().Slot(lease.SlotId).ShouldNotBeNull();
            slot.State.ShouldBe(WorkspaceSlotStates.Free);
            slot.Path.ShouldBe(lease.Path);
            slot.LeaseGeneration.ShouldBe(lease.Generation);
            slot.DirectoryGeneration.ShouldBe(1);
            slot.LastResetKind.ShouldBe(kind);
            ScratchGit.HeadRef(lease.Path).ShouldBe(Scratch.Base);
            return slot;
        }

        internal async Task Refused(string reason, CancellationToken ct)
        {
            var count = Pool.Ledger().Slots.Count;
            var failure = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => Pool.LeaseAsync(B, ct));
            failure.Message.ShouldBe(reason);
            Pool.Ledger().Slots.Count.ShouldBe(count);
        }
    }

    private static bool Exists(string root, string name) => File.Exists(Path.Combine(root, name));
    private static void Present(string root, string name)
    {
        Exists(root, name).ShouldBeTrue(name);
        File.ReadAllText(Path.Combine(root, name)).ShouldBe("x", name);
    }
    private static string DiskBudget => WorkspaceSlotCodes.UnavailableDetail(WorkspaceSlotCodes.DiskBudget);

    private const string TestBin = "tests/area/P/bin/Debug/result.dll";
    private const string TestObj = "tests/P/obj/assets";

    private static void Sparse(string root, string relative, long bytes)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        file.SetLength(bytes);
    }

    [Test]
    [Arguments(19_239_604_224L, 17_170_489_344L)]
    [Arguments(22L * FakeDisk.GiB, 21L * FakeDisk.GiB)]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2908_Over_estimate_under_pool_share_trims_only_test_output(long total, long output, CancellationToken ct)
    {
        using var w = new World(capacity: 1);
        var lease = await w.Pool.LeaseAsync(w.A, ct);
        var path = lease.Path;
        Sparse(path, TestBin, output - 1);
        Plant(path, TestObj);
        Sparse(path, Bin, total - output);
        Plant(path, "testsuite/P/bin/keep");
        Plant(path, "tests/P/bin/node_modules/keep");
        Plant(path, "tests/linked/obj/keep");
        NativeHardLink.Create(path + "/tests/linked/obj/alias", path + "/tests/linked/obj/keep");

        (await w.Settle(lease, ct)).ShouldBe("released");

        w.Free(lease, "trim").LastColdReset.ShouldBeNull();
        Directory.Exists(path + "/tests/area/P/bin").ShouldBeFalse();
        Directory.Exists(path + "/tests/P/obj").ShouldBeFalse();
        new FileInfo(path + "/" + Bin).Length.ShouldBe(total - output);
        Present(path, "testsuite/P/bin/keep");
        Present(path, "tests/P/bin/node_modules/keep");
        Present(path, "tests/linked/obj/keep");
        Present(path, "tests/linked/obj/alias");
        w.Disk.Measured.ShouldBe(new[] { path });
    }

    [Test]
    [Arguments(0, "warm")]
    [Arguments(1, "trim")]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2908_Test_trim_uses_the_configured_estimate(int extra, string kind, CancellationToken ct)
    {
        using var w = new World(capacity: 1);
        w.Pool.Settings.SlotBytesEstimateGiB = 4;
        var lease = await w.Lease(ct, 8 * FakeDisk.GiB + extra);
        Plant(lease.Path, TestBin);
        (await w.Settle(lease, ct)).ShouldBe("released");
        w.Free(lease, kind);
        Present(lease.Path, Bin);
        Exists(lease.Path, TestBin).ShouldBe(extra == 0);
    }

    [Test]
    [Arguments("dirty")]
    [Arguments("unpushed")]
    [Arguments("nested_unpushed")]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2908_Test_trim_keeps_unpublished_work(string reason, CancellationToken ct)
    {
        using var w = new World(capacity: 1);
        var lease = await w.Lease(ct, 18 * FakeDisk.GiB);
        Plant(lease.Path, TestObj);
        var repo = lease.Path;
        if (reason == "nested_unpushed")
        {
            repo += "/tests/area/P/bin/repo";
            Directory.CreateDirectory(repo);
            ScratchGit.InitOnMain(repo, "slot");
        }
        Plant(repo, "only-copy");
        if (reason != "dirty") ScratchGit.CommitPath(repo, "only-copy", "private", "slot");

        (await w.Settle(lease, ct)).ShouldBe("quarantined");
        w.Pool.Ledger().QuarantinedDirectories.Single().Reason.ShouldBe(reason);
        Present(repo, "only-copy");
        Present(lease.Path, TestObj);
        Present(lease.Path, Bin);
    }

    [Test]
    [Arguments(TestBin, "removed")]
    [Arguments(TestObj, "removed")]
    [Arguments("nested/bin/only-copy", "unproven_content")]
    [Arguments("only-copy", "dirty_or_status_unknown")]
    [NativeLinuxOnly("CARD-2943: Windows does not recheck or remove a quarantined folder yet")]
    public async Task C2908_Quarantine_exempts_only_exact_ignored_output(string file, string expected, CancellationToken ct)
    {
        using var w = new World();
        w.Pool.Settings.LingerRetries = 0;
        w.Pool.Settings.AutoReleaseVerifiedQuarantines = true;
        var lease = await w.Pool.LeaseAsync(w.A, ct);
        var registration = GitDir(lease.Path);
        w.Scratch.Processes.Holders = _ => [new(1234, "fixture", "cwd")];
        (await w.Settle(lease, ct)).ShouldBe("quarantined");
        w.Scratch.Processes.Holders = _ => [];
        const long bytes = (20L << 30) + 1;
        Sparse(lease.Path, file, bytes);
        new FileInfo(lease.Path + "/" + file).Length.ShouldBe(bytes);

        await w.Pool.MaintainAsync(ct);

        var row = w.Pool.Ledger().QuarantinedDirectories.Single();
        if (expected == "removed")
        {
            row.Outcome.ShouldBe("removed: automatic settled-task recheck");
            row.Disposition.ShouldBe("Pushed");
            Directory.Exists(lease.Path).ShouldBeFalse();
            Directory.Exists(registration).ShouldBeFalse();
            return;
        }
        row.IsOpen.ShouldBeTrue();
        row.AutoRemovalStarted.ShouldBeFalse();
        row.Outcome.ShouldBe("automatic: " + expected);
        new FileInfo(lease.Path + "/" + file).Length.ShouldBe(bytes);
        File.Exists(registration + "/locked").ShouldBeTrue();
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task Allowance(CancellationToken ct)
    {
        foreach (var (quarantine, population, allowance) in new (long?, int, long)[]
                 { (Q, 1, Share), (Q, 19, 9_044_498_600), (null, 1, NoQ), (Residual, 1, 0), (Residual + 1, 1, 0) })
        {
            using var w = new World();
            if (quarantine.HasValue) w.Quarantine(quarantine.Value);
            var lease = await w.Lease(ct, allowance + 1);
            if (population > 1) w.Occupy(2, population - 1);
            (await w.Settle(lease, ct)).ShouldBe("released");
            w.Free(lease, "trim");
            w.Disk.Measured.ShouldBe(new[] { lease.Path });
            Exists(lease.Path, Bin).ShouldBeFalse();
        }

        foreach (var delta in new[] { -1, 0 })
        {
            using var w = new World();
            w.Quarantine();
            var lease = await w.Lease(ct, Share + delta);
            (await w.Settle(lease, ct)).ShouldBe("released");
            w.Free(lease, "warm");
            Present(lease.Path, Bin);
        }

        using var unknown = new World();
        var path = unknown.Quarantine(0, 0);
        var warm = await unknown.Lease(ct);
        (await unknown.Settle(warm, ct)).ShouldBe("released");
        unknown.Disk.Measured.ShouldBeEmpty();
        unknown.Free(warm, "warm");
        await unknown.Pool.MaintainAsync(ct);
        unknown.Disk.Measured.ShouldBe(new[] { path, warm.Path });
        unknown.Free(warm, "trim");

        using var retained = new World();
        var dependency = await retained.Pool.LeaseAsync(retained.A, ct);
        retained.Disk.Bytes[dependency.Path] = Residual;
        Plant(dependency.Path, First);
        (await retained.Settle(dependency, ct)).ShouldBe("released");
        retained.Free(dependency, "warm");
        Present(dependency.Path, First);
    }

    private static NativeHardLink.Observation Dependencies(string path, bool linked)
    {
        Plant(path, First);
        if (linked)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path + "/" + Second)!);
            NativeHardLink.Create(path + "/" + Second, path + "/" + First);
        }
        else Plant(path, Second);
        var first = NativeHardLink.Observe(path + "/" + First);
        first.Links.ShouldBe(linked ? 2u : 1u);
        (NativeHardLink.Observe(path + "/" + Second) == first).ShouldBe(linked);
        Plant(path, "client/dist/bin/kept");
        Plant(path, Obj);
        Plant(path, "src/P/bin/Release/a");
        return first;
    }

    private static void CheckDependencies(string path, NativeHardLink.Observation original)
    {
        Present(path, First);
        Present(path, Second);
        Present(path, "client/dist/bin/kept");
        NativeHardLink.Observe(path + "/" + First).ShouldBe(original);
        if (original.Links == 2) NativeHardLink.Observe(path + "/" + Second).ShouldBe(original);
    }

    private static PhoneHomeWorkspaceSlotColdResetRequest Cold() => new(Guid.NewGuid(), ["ws-01"], false, "operator", "explicit");

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task SettledClean(CancellationToken ct)
    {
        foreach (var linked in new[] { true, false })
        {
            using var release = new World();
            using var catchUp = new World();
            using var cold = new World();
            var a = await release.Lease(ct);
            var b = await catchUp.Warm(ct);
            var c = await cold.Warm(ct);
            var one = Dependencies(a.Path, linked);
            var two = Dependencies(b.Path, linked);
            Dependencies(c.Path, linked);
            Plant(a.Path, Report);
            Plant(a.Path, "other/bin/node_modules/x");
            Plant(a.Path, "other/bin/ordinary");
            Plant(a.Path, "one/obj/link");
            NativeHardLink.Create(a.Path + "/one/obj/alias", a.Path + "/one/obj/link");
            Plant(a.Path, "two/bin/link");
            Directory.CreateDirectory(a.Path + "/three/obj");
            NativeHardLink.Create(a.Path + "/three/obj/alias", a.Path + "/two/bin/link");
            Plant(a.Path, "four/bin/link");
            NativeHardLink.Create(a.Path + "/client/dist/alias", a.Path + "/four/bin/link");
            var releaseResult = await release.Settle(a, ct);
            await catchUp.Pool.MaintainAsync(ct);
            var request = Cold();
            var explicitResult = (await cold.Pool.ColdResetAsync(request, ct)).Slots.Single().Outcome;
            var quarantine = cold.Pool.Ledger().QuarantinedDirectories.SingleOrDefault();
            Console.WriteLine("release/maintenance/explicit " + releaseResult + "/" +
                catchUp.Pool.Ledger().Slot(b.SlotId)!.LastResetKind + "/" + explicitResult + " " + quarantine?.Error);
            // CARD-2688: the linked esbuild pair no longer quarantines a clean slot.
            quarantine.ShouldBeNull(quarantine?.Error);
            explicitResult.ShouldBe("cold_reset");
            cold.Free(c, "cold").LastColdReset!.RequestId.ShouldBe(request.RequestId.ToString("D"));
            foreach (var name in new[] { First, Second, Bin, Obj, "client/dist/bin/kept" })
                Exists(c.Path, name).ShouldBeFalse(name);

            releaseResult.ShouldBe("released");
            foreach (var (world, lease, before) in new[] { (release, a, one), (catchUp, b, two) })
            {
                Exists(lease.Path, Bin).ShouldBeFalse("oversized ignored Debug output in original root");
                Directory.Exists(lease.Path + "/src/P/bin").ShouldBeFalse();
                Directory.Exists(lease.Path + "/src/P/obj").ShouldBeFalse();
                CheckDependencies(lease.Path, before);
                var slot = world.Free(lease, "trim");
                slot.LastColdReset.ShouldBeNull();
                slot.ColdResetPending.ShouldBeNull();
                var state = world.Pool.Ledger();
                state.ColdResetRequests.ShouldBeEmpty();
                state.QuarantinedDirectories.ShouldBeEmpty();
                state.Settlements!.Single().TaskId.ShouldBe(TaskA);
                File.ReadAllText(lease.Path + "/src/P/P.csproj").ShouldBe("<Project />");
            }
            Present(release.Pool.RetainedRoot + "/" + TaskA.ToString("N") + "/" + a.Generation, Report);
            foreach (var kept in new[] { "other/bin/node_modules/x", "other/bin/ordinary", "one/obj/link",
                         "one/obj/alias", "two/bin/link", "three/obj/alias", "four/bin/link", "client/dist/alias" })
                Present(a.Path, kept);
        }

        using var atLimit = new World();
        var warm = await atLimit.Lease(ct, NoQ);
        var identity = Dependencies(warm.Path, true);
        Plant(warm.Path, Report);
        (await atLimit.Settle(warm, ct)).ShouldBe("released");
        atLimit.Free(warm, "warm");
        CheckDependencies(warm.Path, identity);
        Present(warm.Path, Bin);
        Present(warm.Path, "src/P/bin/Release/a");
        Present(warm.Path, Obj);
        Present(atLimit.Pool.RetainedRoot + "/" + TaskA.ToString("N") + "/1", Report);
    }

    // CARD-2688. One inode has three names in two candidates (client/node_modules/ and src/P/obj/), and a
    // fourth candidate name is linked to a file outside the slot. BeforeCandidate runs after the inventory and
    // before each candidate's delete, so the test changes a file there exactly once.
    [Test]
    [Arguments("clean")]
    [Arguments("write")]
    [Arguments("mtime")]
    [Arguments("mode")]
    [Arguments("link")]
    [Arguments("before")]
    [Arguments("outside")]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task HardLinkedColdReset(string change, CancellationToken ct)
    {
        const string later = "src/P/obj/esbuild";
        const string kept = "src/P/obj/kept";
        using var w = new World();
        var c = await w.Warm(ct);
        var path = c.Path;
        Dependencies(path, linked: true);
        NativeHardLink.Create(path + "/" + later, path + "/" + First);
        var outside = w.Scratch.Root + "/outside";
        Plant(outside, "keep");
        NativeHardLink.Create(path + "/" + kept, outside + "/keep");
        NativeHardLink.Observe(path + "/" + First).Links.ShouldBe(3u);
        var changed = false;
        w.Pool.BeforeCandidate = _ =>
        {
            var due = change == "before"
                ? !Exists(path, "client/dist/bin/kept") && Exists(path, First)
                : !Exists(path, First);
            if (change == "clean" || changed || !due)
                return;
            changed = true;
            var target = path + "/" + (change == "before" ? Second : later);
            switch (change)
            {
                case "write" or "before": File.AppendAllText(target, "y"); break;
                case "mtime": File.SetLastWriteTimeUtc(target, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)); break;
                case "mode": File.SetUnixFileMode(target, UnixFileMode.UserRead); break;
                case "link": NativeHardLink.Create(outside + "/extra", target); break;
                case "outside": File.AppendAllText(outside + "/keep", "y"); break;
            }
        };

        var result = (await w.Pool.ColdResetAsync(Cold(), ct)).Slots.Single().Outcome;

        var quarantine = w.Pool.Ledger().QuarantinedDirectories.SingleOrDefault();
        Console.WriteLine("change=" + change + " result=" + result + " " + quarantine?.Error);
        if (change == "clean")
        {
            quarantine.ShouldBeNull(quarantine?.Error);
            result.ShouldBe("cold_reset");
            foreach (var name in new[] { First, Second, later, kept, Obj, "client/dist/bin/kept" })
                Exists(path, name).ShouldBeFalse(name);
            Present(outside, "keep");
            NativeHardLink.Observe(outside + "/keep").Links.ShouldBe(1u);
            return;
        }

        changed.ShouldBeTrue();
        result.ShouldBe("quarantined");
        quarantine.ShouldNotBeNull();
        (quarantine.Class, quarantine.Reason).ShouldBe(("filesystem", "cold-reset"));
        quarantine.Error.ShouldEndWith("changed_since_inventory: " + change switch
        {
            "before" => "@esbuild/linux-x64/bin/esbuild",
            "outside" => "kept",
            _ => "esbuild",
        });
        // The refused names and their content stay. Only this slot's names could ever go.
        File.ReadAllText(outside + "/keep").ShouldBe(change == "outside" ? "xy" : "x");
        NativeHardLink.Observe(outside + "/keep").Links.ShouldBe(2u);
        Exists(path, kept).ShouldBeTrue();
        File.ReadAllText(path + "/" + later).ShouldBe(change is "write" or "before" ? "xy" : "x");
        if (change == "before")
        {
            File.ReadAllText(path + "/" + First).ShouldBe("xy");
            File.ReadAllText(path + "/" + Second).ShouldBe("xy");
        }
        else
        {
            Exists(path, First).ShouldBeFalse();
            Exists(path, Second).ShouldBeFalse();
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task Fence(CancellationToken ct)
    {
        using var clear = new World();
        var control = await clear.Lease(ct);
        (await clear.Settle(control, ct)).ShouldBe("released");
        Exists(control.Path, Bin).ShouldBeFalse();

        foreach (var mode in new[] { "held", "unreadable", "unsettled", "terminal", "direct" })
        {
            var fence = new WorkspaceSlotFenceFile("lock", _ => mode == "unreadable"
                ? throw new IOException() : mode == "held");
            using var w = new World(fence: fence);
            if (mode == "direct") w.Pool.OpenDirect(() => Peer.StoreId);
            var request = mode == "direct" ? w.Scratch.RequestA() with { BoundAttempt = 1 } : w.A;
            var lease = await w.Lease(ct, request: request);
            if (mode == "terminal")
            {
                var terminal = new TerminalSlotRelease(Peer.RunnerId, Peer.StoreId, lease.SlotId, lease.Generation,
                    TaskA, 1, Guid.NewGuid(), request.PreparationId, BranchA, lease.Path);
                (await w.Pool.ReleaseTerminalAsync(terminal, _ => false, _ => Task.CompletedTask, ct)).Outcome.ShouldBe("released");
            }
            else (await w.Settle(lease, ct, settled: mode != "unsettled")).ShouldBe("released");
            Present(lease.Path, Bin);
            w.Free(lease, "warm");
            if (mode is "held" or "unreadable" or "direct") await w.Pool.MaintainAsync(ct);
            w.Disk.Measured.ShouldBeEmpty(mode);
        }
    }

    [Test]
    public async Task A_cold_request_waits_for_the_fence(CancellationToken ct)
    {
        var held = true;
        using var w = new World(fence: new WorkspaceSlotFenceFile("lock", _ => held));
        var lease = await w.Lease(ct, 1);
        Dependencies(lease.Path, false);
        var request = Cold();
        (await w.Pool.ColdResetAsync(request, ct)).Slots.Single().Outcome.ShouldBe("pending");
        var mark = request.RequestId.ToString("D");
        (await w.Settle(lease, ct)).ShouldBe("released");
        w.Free(lease, "warm").ColdResetPending!.RequestId.ShouldBe(mark);
        Present(lease.Path, Bin);
        var next = await w.Pool.LeaseAsync(w.B, ct);
        held = false;
        (await w.Settle(next, ct, task: TaskB)).ShouldBe("released");
        var slot = w.Free(next, "cold");
        slot.ColdResetPending.ShouldBeNull();
        slot.LastColdReset!.RequestId.ShouldBe(mark);
        w.Disk.Measured.ShouldBeEmpty();
        foreach (var name in new[] { First, Second, Bin, Obj, "client/dist/bin/kept" })
            Exists(lease.Path, name).ShouldBeFalse(name);
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task CatchUp(CancellationToken ct)
    {
        using var w = new World();
        var a = await w.Lease(ct, Share + 1);
        var b = await w.Lease(ct, Share + 1, w.B);
        var first = Dependencies(a.Path, true);
        var second = Dependencies(b.Path, true);
        (await w.Settle(a, ct, false)).ShouldBe("released");
        (await w.Settle(b, ct, false, TaskB)).ShouldBe("released");
        var age = w.Free(a, "warm").IdleSince;
        var q = w.Quarantine(hint: 1);
        var leased = w.Occupy(3);
        Plant(leased, Bin);
        var irreducible = w.Occupy(4);
        Plant(irreducible, First);
        w.Disk.Bytes[irreducible] = Residual;
        w.Seed(state =>
        {
            var row = state.Slot("ws-04")!;
            row.State = WorkspaceSlotStates.Free;
            row.LastResetKind = "warm";
            row.TaskId = null;
            foreach (var (n, kind) in new[] { (5, "trim"), (6, "cold") })
                state.Slots.Add(new() { Id = "ws-0" + n, Number = n, Path = w.Scratch.Slot("ws-0" + n), LastResetKind = kind });
        });
        var executor = w.Executor();
        await executor.MaintainAsync(ct);
        Exists(a.Path, Bin).ShouldBeFalse("lower slot wins a tie with scheduling disabled");
        w.Free(a, "trim").IdleSince.ShouldBe(age);
        CheckDependencies(a.Path, first);
        w.Free(b, "warm");
        Present(b.Path, Bin);
        CheckDependencies(b.Path, second);
        w.Disk.Measured.ShouldBe(new[] { q, a.Path, b.Path, irreducible });
        w.Disk.Measured.Clear();
        w.Scratch.Clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromTicks(1));
        await executor.MaintainAsync(ct);
        w.Disk.Measured.ShouldBeEmpty();
        w.Scratch.Clock.Advance(TimeSpan.FromTicks(1));
        await executor.MaintainAsync(ct);
        w.Free(b, "trim");
        Exists(b.Path, Bin).ShouldBeFalse();
        CheckDependencies(b.Path, second);
        w.Disk.Measured.ShouldBe(new[] { q, b.Path, irreducible });
        w.Disk.Measured.Clear();
        using var reopened = w.Scratch.Pool(w.Pool.Settings, 10, w.Service);
        await w.Executor().MaintainAsync(ct);
        w.Disk.Measured.ShouldBe(new[] { q, irreducible });
        reopened.Ledger().Settlements!.Count.ShouldBe(2);
        Present(q, "kept");
        Present(leased, Bin);
        Present(irreducible, First);

        using var unequal = new World();
        var small = await unequal.Lease(ct);
        var large = await unequal.Lease(ct, NoQ + 2, unequal.B);
        (await unequal.Settle(small, ct, false)).ShouldBe("released");
        (await unequal.Settle(large, ct, false, TaskB)).ShouldBe("released");
        await unequal.Pool.MaintainAsync(ct);
        Present(small.Path, Bin);
        Exists(large.Path, Bin).ShouldBeFalse();
    }

    private static async Task ProveClean(CancellationToken ct)
    {
        using var w = new World();
        var lease = await w.Warm(ct);
        await w.Pool.MaintainAsync(ct);
        Exists(lease.Path, Bin).ShouldBeFalse("clean Free root should be trimmed");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task Reservation(CancellationToken ct)
    {
        await ProveClean(ct);
        using var w = new World();
        var a = await w.Warm(ct);
        var gate = new RunnerWorkspaceUseGate(new(w.Scratch.Root + "/journal", Peer.StoreId.ToString()));
        w.Service.WorkspaceUseGate = gate;
        gate.CompleteCensus();
        var occupied = true;
        gate.RecordOwner(a.Path, Guid.NewGuid(), () => occupied);
        await w.Pool.MaintainAsync(ct);
        Present(a.Path, Bin);
        w.Free(a, "warm");
        occupied = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        w.Pool.PhaseCut = phase => { if (phase == "trim-reserved") stop.Cancel(); };
        await Should.ThrowAsync<OperationCanceledException>(() => w.Pool.MaintainAsync(stop.Token));
        w.Free(a, "warm");
        Present(a.Path, Bin);

        w.Pool.PhaseCut = phase => { if (phase == "before-trim-clean") throw new IOException("cut"); };
        await Should.ThrowAsync<IOException>(() => w.Pool.MaintainAsync(ct));
        w.Pool.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.ColdResetting);
        using var reopened = w.Scratch.Pool(w.Pool.Settings, 10, w.Service);
        await reopened.RecoverAsync(null, ct);
        var recovered = reopened.Ledger().Slot(a.SlotId)!;
        recovered.State.ShouldBe(WorkspaceSlotStates.Free);
        recovered.LastResetKind.ShouldBe("warm");
        recovered.LastColdReset.ShouldBeNull();
        Present(a.Path, Bin);
        await reopened.MaintainAsync(ct);
        Exists(a.Path, Bin).ShouldBeFalse();
        reopened.Ledger().Settlements!.Count.ShouldBe(1);

        foreach (var lose in new[] { true, false })
        {
            using var race = new World();
            var old = await race.Warm(ct);
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var proceed = new ManualResetEventSlim();
            race.Pool.PhaseCut = phase =>
            {
                if (phase != (lose ? "trim-selected" : "before-trim-clean")) return;
                reached.TrySetResult();
                proceed.Wait(ct);
            };
            var maintain = Task.Run(() => race.Pool.MaintainAsync(ct), ct);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            race.Pool.WaitingForRelease = () => waiting.TrySetResult();
            Task<WorkspaceSlotLease>? lease = null;
            try
            {
                await reached.Task.WaitAsync(ct);
                lease = race.Pool.LeaseAsync(race.B, ct);
                if (lose) await lease;
                else await waiting.Task.WaitAsync(ct);
            }
            finally
            {
                proceed.Set();
                await maintain;
                if (lease is not null) await lease;
            }
            var next = await lease;
            next.Path.ShouldBe(old.Path);
            next.Generation.ShouldBe(old.Generation + 1);
            ScratchGit.Head(next.Path).ShouldBe(race.Scratch.ShaB);
            Exists(next.Path, Bin).ShouldBe(lose);
            race.Pool.Ledger().Slots.Single().TaskId.ShouldBe(TaskB);
        }

        using var skip = new World();
        var free = await skip.Warm(ct);
        foreach (var edit in new Action<WorkspaceSlotLedgerState>[]
                 {
                     state => state.Slot(free.SlotId)!.ColdResetPending = new() { RequestId = "operator" },
                     state => state.Slot(free.SlotId)!.TaskId = TaskA,
                     state => state.Slot(free.SlotId)!.Creation = new(1, skip.Scratch.Base),
                     state => state.QuarantinedDirectories.Add(new() { Path = free.Path, SlotId = free.SlotId, DirectoryGeneration = 1 })
                 })
        {
            var original = skip.Pool.Ledger();
            skip.Seed(edit);
            await skip.Pool.MaintainAsync(ct);
            Present(free.Path, Bin);
            skip.Disk.Measured.ShouldBeEmpty();
            using var ledger = new RunnerWorkspaceSlotLedger(skip.Pool.LedgerRoot);
            ledger.Write(original);
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task Reconnect(CancellationToken ct)
    {
        using var w = new World();
        var executor = w.Executor();
        await executor.MaintainAsync(ct);
        var old = await w.Warm(ct);
        var history = w.Pool.Ledger().Settlements!.Single();
        var idle = w.Free(old, "warm").IdleSince;
        w.Scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        w.Pool.PhaseCut = phase => { if (phase == "before-trim-clean") disconnect.Cancel(); };
        await Should.ThrowAsync<OperationCanceledException>(() => executor.MaintainAsync(disconnect.Token));
        w.Pool.Ledger().Slots.Single().State.ShouldBe(WorkspaceSlotStates.ColdResetting);
        w.Pool.PhaseCut = null;
        await executor.MutationLock.WaitAsync(ct);
        try
        {
            await executor.PrepareMirrorAsync(TaskB, ct);
            w.Free(old, "trim").IdleSince.ShouldBe(idle);
            var next = await w.Pool.LeaseAsync(w.B, ct);
            next.Path.ShouldBe(old.Path);
            next.Generation.ShouldBe(old.Generation + 1);
            ScratchGit.Head(next.Path).ShouldBe(w.Scratch.ShaB);
            w.Pool.Ledger().Settlements!.Single().ShouldBe(history);
        }
        finally { executor.MutationLock.Release(); }
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task InterruptedOutput(CancellationToken ct)
    {
        foreach (var maintenance in new[] { true, false })
        {
            using var w = new World();
            var old = maintenance ? await w.Warm(ct) : await w.Lease(ct);
            const string dll = "src/P/bin/Debug/P.dll";
            const string deps = "src/P/bin/Debug/P.deps.json";
            const string stamp = "src/P/obj/checkpoint-build-source.json";
            Plant(old.Path, dll);
            Plant(old.Path, deps);
            Plant(old.Path, stamp);
            w.Pool.BeforeTrimEntry = path =>
            {
                if (Path.GetFileName(path) != "P.dll") return;
                File.Exists(path).ShouldBeTrue();
                File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "P.deps.json")).ShouldBeFalse();
                throw new OperationCanceledException("cut between unlinks");
            };
            await Should.ThrowAsync<OperationCanceledException>(() =>
                maintenance ? w.Pool.MaintainAsync(ct) : w.Settle(old, ct));
            Present(old.Path, stamp);
            w.Disk.Bytes[old.Path] = NoQ - 1;
            using var reopened = w.Scratch.Pool(w.Pool.Settings, 10, w.Service);
            await reopened.RecoverAsync(null, ct);
            reopened.Ledger().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Free);
            var next = await reopened.LeaseAsync(w.B, ct);
            next.Path.ShouldBe(old.Path);
            Exists(next.Path, dll).ShouldBeFalse("a partially deleted build cannot be reused");
            Exists(next.Path, deps).ShouldBeFalse();
            Present(next.Path, stamp);
            Directory.EnumerateFiles(next.Path + "/src/P", "P.dll", SearchOption.AllDirectories).ShouldBeEmpty();
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "rename")]
    private static extern int Rename(byte[] source, byte[] target);

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task AmbiguousName(CancellationToken ct)
    {
        using var w = new World(1);
        var root = w.Occupy(1);
        Plant(root, Bin);
        Plant(root, "alias-\uFFFD");
        Plant(root, "original", "larger than the alias");
        var original = System.Text.Encoding.UTF8.GetBytes(root + "/original\0");
        byte[] invalid = [.. System.Text.Encoding.UTF8.GetBytes(root + "/alias-"), 0xff, 0];
        Rename(original, invalid).ShouldBe(0);
        try
        {
            var size = w.Disk.Physical!.Measure(root, new(w.Scratch.Clock, TimeSpan.FromSeconds(8), ct), true);
            await w.Refused(DiskBudget, ct);
            size.Bytes.ShouldBeNull();
            size.Output.ShouldBeNull();
            size.Unknown.ShouldBe("ambiguous_filename");
        }
        finally { Rename(invalid, original).ShouldBe(0); }
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task Custody(CancellationToken ct)
    {
        await ProveClean(ct);
        foreach (var reason in new[] { "dirty", "unpushed", "nested_unpushed", "lingering" })
        {
            using var w = new World();
            var lease = await w.Warm(ct);
            var path = lease.Path;
            var nested = path + "/src/P/bin/repo";
            string? lost = null;
            switch (reason)
            {
                case "dirty": Plant(path, "only-copy"); break;
                case "unpushed":
                    Plant(path, "unpublished");
                    lost = ScratchGit.CommitPath(path, "unpublished", "late", "slot");
                    ScratchGit.DetachAt(path, w.Scratch.Base);
                    break;
                case "nested_unpushed":
                    Directory.CreateDirectory(nested);
                    ScratchGit.InitOnMain(nested, "slot");
                    Plant(nested, "only-copy");
                    ScratchGit.CommitPath(nested, "only-copy", "late", "slot");
                    break;
                case "lingering":
                    w.Scratch.Processes.Holders = p => p == path ? [new(42, "find", "fd")] : [];
                    break;
            }
            await w.Pool.MaintainAsync(ct);
            if (reason == "dirty") Present(path, "only-copy");
            if (lost != null) File.ReadAllText(GitDir(path) + "/logs/HEAD").ShouldContain(lost);
            if (reason == "nested_unpushed") Present(nested, "only-copy");
            Present(path, Bin);
            var entry = w.Pool.Ledger().QuarantinedDirectories.Single();
            entry.Class.ShouldBe("custody");
            entry.Reason.ShouldBe(reason);
            entry.Path.ShouldBe(path);
        }

        using var evidence = new World();
        var slot = await evidence.Lease(ct);
        Plant(slot.Path, Report);
        evidence.Scratch.FileSystem.CopyFault = _ => new IOException("copy");
        (await evidence.Settle(slot, ct)).ShouldBe("quarantined");
        var q = evidence.Pool.Ledger().QuarantinedDirectories.Single();
        q.Path.ShouldBe(slot.Path);
        q.Reason.ShouldBe("evidence");
        Present(slot.Path, Report);
        Present(slot.Path, Bin);
        evidence.Disk.Measured.Count.ShouldBe(1, "only quarantine recording");

        foreach (var persists in new[] { true, false })
        {
            using var w = new World();
            var lease = await w.Lease(ct);
            w.Scratch.Processes.Holders = p => p == lease.Path ? [new(42, "find", "fd")] : [];
            foreach (var minutes in new[] { 1, 2, 4 })
            {
                (await w.Settle(lease, ct)).ShouldBe("deferred");
                w.Pool.Ledger().Slot(lease.SlotId)!.NextLingerAt.ShouldBe(w.Scratch.Clock.GetUtcNow().AddMinutes(minutes));
                Present(lease.Path, Bin);
                w.Scratch.Clock.Advance(TimeSpan.FromMinutes(minutes));
            }
            w.Disk.Measured.ShouldBeEmpty();
            if (!persists) w.Scratch.Processes.Holders = _ => [];
            (await w.Settle(lease, ct)).ShouldBe(persists ? "quarantined" : "released");
            if (persists) w.Pool.Ledger().QuarantinedDirectories.Single().Reason.ShouldBe("lingering");
            Exists(lease.Path, Bin).ShouldBe(persists);
        }

        using var links = new World();
        var root = await links.Warm(ct);
        var outside = links.Scratch.Root + "/outside";
        Plant(outside, "kept");
        Directory.CreateSymbolicLink(root.Path + "/src/P/bin/redirect", outside);
        await links.Pool.MaintainAsync(ct);
        links.Free(root, "trim");
        Present(outside, "kept");
        Exists(root.Path, Bin).ShouldBeFalse();

        // A tracked name keeps Git from offering the whole bin/. Never promote its ignored
        // children to a directory clean. A sibling obj/ still qualifies.
        using var tracked = new World();
        var original = await tracked.Warm(ct);
        var checkout = original.Path;
        Plant(checkout, Obj);
        const string source = "src/P/bin/tracked";
        File.Copy(checkout + "/README.md", checkout + "/" + source);
        using (var repo = new LibGit2Sharp.Repository(checkout))
        {
            repo.Index.Add((LibGit2Sharp.Blob)repo.Lookup(repo.Index["README.md"].Id),
                source, LibGit2Sharp.Mode.NonExecutableFile);
            repo.Index.Write();
            var head = repo.Commit("tracked output", ScratchGit.Sig(), ScratchGit.Sig(), new LibGit2Sharp.CommitOptions());
            ScratchGit.SetRef(checkout, "refs/remotes/origin/published", head.Sha);
        }
        await tracked.Pool.MaintainAsync(ct);
        tracked.Pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        File.ReadAllText(checkout + "/" + source).ShouldBe("c0824");
        Present(checkout, Bin);
        Exists(checkout, Obj).ShouldBeFalse();
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task Partial(CancellationToken ct)
    {
        var handles = 0;
        IEnumerable<string> LateFault(string path)
        {
            handles++;
            try
            {
                yield return path + "/prefix";
                throw new IOException("late enumeration refusal");
            }
            finally { handles--; }
        }
        var fault = new PhysicalWorkspaceSlotDiskProbe { Enumerate = LateFault };
        using var partial = new World(1);
        var occupied = partial.Occupy(1);
        Plant(occupied, "prefix");
        partial.Disk.Physical = fault;
        await partial.Refused(DiskBudget, ct);
        handles.ShouldBe(0);
        var result = fault.Measure(occupied, new(partial.Scratch.Clock, TimeSpan.FromSeconds(8), ct), true);
        result.Bytes.ShouldBeNull();
        result.Output.ShouldBeNull();
        result.Unknown.ShouldBe("IOException");
        handles.ShouldBe(0);

        using var warm = new World();
        var slot = await warm.Lease(ct);
        Plant(slot.Path, "src/P/bin/prefix");
        warm.Disk.Physical = new PhysicalWorkspaceSlotDiskProbe
        {
            Enumerate = path => path.EndsWith("/bin", StringComparison.Ordinal)
                ? LateFault(path) : Directory.EnumerateFileSystemEntries(path)
        };
        warm.Scratch.Processes.Holders = _ =>
        {
            handles.ShouldBe(0, "sizing handles must close before custody checks");
            return [];
        };
        (await warm.Settle(slot, ct)).ShouldBe("released");
        warm.Free(slot, "warm");
        await warm.Pool.MaintainAsync(ct);
        Present(slot.Path, Bin);
        warm.Free(slot, "warm");
        warm.Disk.Measured.ShouldBe(new[] { slot.Path, slot.Path });
        handles.ShouldBe(0);

        using var dirty = new World();
        var abandoned = await dirty.Lease(ct);
        Plant(abandoned.Path, "prefix");
        dirty.Disk.Physical = fault;
        (await dirty.Settle(abandoned, ct)).ShouldBe("quarantined");
        dirty.Pool.Ledger().QuarantinedDirectories.Single().Bytes.ShouldBe(0);
        handles.ShouldBe(0);

        IEnumerable<string> Timed(World world, string path, TimeSpan elapsed, Action? cancel = null)
        {
            handles++;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(path)) yield return entry;
                world.Scratch.Clock.Advance(elapsed);
                cancel?.Invoke();
            }
            finally { handles--; }
        }
        foreach (var delta in new[] { -1, 0 })
        {
            using var w = new World();
            var lease = await w.Lease(ct);
            w.Disk.Physical = new PhysicalWorkspaceSlotDiskProbe
            {
                Enumerate = path => path.EndsWith("/Debug", StringComparison.Ordinal)
                    ? Timed(w, path, TimeSpan.FromSeconds(8) + TimeSpan.FromTicks(delta))
                    : Directory.EnumerateFileSystemEntries(path)
            };
            (await w.Settle(lease, ct)).ShouldBe("released");
            w.Free(lease, delta == 0 ? "warm" : "trim");
            Exists(lease.Path, Bin).ShouldBe(delta == 0);
            handles.ShouldBe(0);
        }

        using var shared = new World(1);
        var active = shared.Occupy(1);
        Plant(active, "one");
        shared.Quarantine();
        shared.Disk.Physical = new PhysicalWorkspaceSlotDiskProbe
        {
            Enumerate = path => Timed(shared, path, TimeSpan.FromSeconds(path == active ? 31 : 29))
        };
        await shared.Refused(DiskBudget, ct);
        shared.Disk.Measured.Count.ShouldBe(2);
        handles.ShouldBe(0);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var canceled = new PhysicalWorkspaceSlotDiskProbe
        {
            Enumerate = path => Timed(shared, path, TimeSpan.FromSeconds(8), cancel.Cancel)
        };
        Should.Throw<OperationCanceledException>(() =>
            canceled.Measure(active, new(shared.Scratch.Clock, TimeSpan.FromSeconds(8), cancel.Token)));
        handles.ShouldBe(0);
        var denied = new PhysicalWorkspaceSlotDiskProbe { Enumerate = _ => throw new UnauthorizedAccessException() };
        denied.Measure(active, new(shared.Scratch.Clock, TimeSpan.FromSeconds(8), ct)).Bytes.ShouldBeNull();

        // No new checkout or ledger writes on a refusal. Reuse the occupied row for invalid roots.
        using var invalid = new World(1);
        var leased = invalid.Occupy(1);
        await invalid.Refused(DiskBudget, ct);
        Directory.CreateDirectory(invalid.Scratch.Worktrees);
        Directory.CreateSymbolicLink(leased, invalid.Scratch.Origin);
        await invalid.Refused(DiskBudget, ct);
        Directory.Delete(leased);
        invalid.Disk.Physical = null;
        invalid.Disk.Bytes[leased] = long.MaxValue;
        invalid.Quarantine();
        await invalid.Refused(DiskBudget, ct);
        invalid.Disk.Measured.Clear();
        invalid.Disk.Bytes.Clear();
        invalid.Seed(state => state.Slots[0].Path = invalid.Scratch.Slot("ws-01-d2"));
        await invalid.Refused(DiskBudget, ct);
        invalid.Disk.Measured.ShouldBeEmpty();
        invalid.Seed(state =>
        {
            state.Slots[0].Path = leased;
            state.QuarantinedDirectories.Clear();
            state.QuarantinedDirectories.Add(new() { SlotId = "ws-01", DirectoryGeneration = 1, Path = leased });
        });
        await invalid.Refused(DiskBudget, ct);
        invalid.Disk.Measured.ShouldBeEmpty();
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task CountOnce(CancellationToken ct)
    {
        using var release = new World();
        var a = await release.Lease(ct, NoQ);
        (await release.Settle(a, ct)).ShouldBe("released");
        release.Disk.Measured.ShouldBe(new[] { a.Path });
        release.Disk.Measured.Clear();
        var quarantine = release.Quarantine();
        release.Occupy(2, 17);
        release.Disk.Physical = null;
        release.Disk.DefaultBytes = Share;
        release.Disk.Bytes[a.Path] = Share;
        release.Pool.DiskAllowsOverflow(release.Pool.Ledger(), ct).ShouldBeTrue();
        release.Disk.Measured.Distinct().Count().ShouldBe(19);
        release.Disk.Measured.Count.ShouldBe(19);
        release.Disk.Measured.ShouldContain(a.Path);
        release.Disk.Measured.ShouldContain(quarantine);
        release.Disk.Bytes[a.Path] += 5;
        release.Pool.DiskAllowsOverflow(release.Pool.Ledger(), ct).ShouldBeFalse();

        // The walker counts both regular names, skips symlinks and only offers exact outer roots.
        var root = release.Scratch.Root + "/node_modules/probe";
        Plant(root, "binary/i");
        Plant(root, "foo/obj/bin/i");
        Plant(root, "client/dist/obj/i");
        Plant(root, First);
        Directory.CreateDirectory(Path.GetDirectoryName(root + "/" + Second)!);
        NativeHardLink.Create(root + "/" + Second, root + "/" + First);
        Plant(root, "bin");
        Directory.CreateSymbolicLink(root + "/obj", release.Scratch.Origin);
        var probe = new PhysicalWorkspaceSlotDiskProbe();
        var measured = probe.Measure(root, new(release.Scratch.Clock, TimeSpan.FromSeconds(8), ct), true);
        measured.Bytes.ShouldBe(6);
        measured.Output!.Single().ShouldBe("foo/obj/");
        Directory.Delete(root + "/obj");

        foreach (var extra in new[] { 0, 1 })
        {
            using var w = new World(1);
            var leased = w.Occupy(1);
            var q = w.Quarantine();
            w.Disk.Physical = null;
            w.Disk.Bytes[leased] = Residual - Q + extra;
            w.Seed(state =>
            {
                state.Slots.Add(new() { State = WorkspaceSlotStates.Failed });
                state.Slots.Add(new() { State = WorkspaceSlotStates.Retired });
                state.QuarantinedDirectories.Add(new() { ClosedAt = T0 });
            });
            if (extra == 0)
            {
                var granted = await w.Pool.LeaseAsync(w.B, ct);
                w.Pool.Ledger().Slot(granted.SlotId)!.CreatedAs.ShouldBe("overflow");
            }
            else await w.Refused(DiskBudget, ct);
            w.Disk.Measured.Order().ShouldBe(new[] { leased, q }.Order());
        }

        const long floor = 96_801_251_737;
        using var incident = new World(1);
        var free = await incident.Warm(ct);
        incident.Disk.Total = 968_012_517_370;
        incident.Disk.Free = 94_207_905_792;
        var first = await incident.Pool.LeaseAsync(incident.B, ct);
        first.Path.ShouldBe(free.Path);
        (await incident.Settle(first, ct, false, TaskB)).ShouldBe("released");
        incident.Pool.Settings.MaxQuarantinedDirectories = 2;
        incident.Quarantine();
        await incident.Refused(WorkspaceSlotCodes.PoolDegraded, ct);
        incident.Quarantine(number: 91);
        await incident.Refused(WorkspaceSlotCodes.PoolDegraded, ct);
        incident.Disk.Free = floor - 1;
        await incident.Refused(WorkspaceSlotCodes.PoolDegraded, ct);
        foreach (var bytes in new[] { floor, floor + 1 })
        {
            incident.Disk.Free = bytes;
            var lease = await incident.Pool.LeaseAsync(incident.B, ct);
            lease.Path.ShouldBe(free.Path);
            (await incident.Settle(lease, ct, false, TaskB)).ShouldBe("released");
        }
        incident.Quarantine(number: 92);
        incident.Disk.Free = Residual;
        await incident.Refused(WorkspaceSlotCodes.PoolDegraded, ct);
        incident.Disk.Measured.ShouldBeEmpty();

        using var low = new World(1);
        low.Occupy(1);
        low.Quarantine();
        low.Disk.Total = 968_012_517_370;
        low.Disk.Free = floor;
        await low.Refused(DiskBudget, ct);
        low.Disk.Measured.ShouldBeEmpty();
    }
}
