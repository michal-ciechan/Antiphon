using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// A phone-home slot clean scans the host's processes twice, whatever the number of output folders: before the first
/// deletion and after the last. A direct runner keeps one scan before every candidate, because its session launches
/// take no slot lock.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor, as for C2627AbandonedSlotScanTests.
public sealed class SlotResetHolderScanTests
{
    private const int Many = 40;
    private static readonly HolderScan Clear = new(true, []);
    private static readonly HolderScan Held = new(true, [new WorkspaceSlotHolder(4242, "fixture", "cwd")]);
    private static readonly HolderScan Incomplete = new(false, []);

    [Test]
    [NativeLinuxOnly("CARD-2943: needs the right to create a symbolic link, which a Windows test user may lack")]
    public async Task An_unreadable_live_process_keeps_the_slot_leased(CancellationToken ct)
    {
        using var scratch = Create();
        var proc = Path.Combine(scratch.Root, "proc");
        var self = Directory.CreateDirectory(Path.Combine(proc, Environment.ProcessId.ToString())).FullName;
        Directory.CreateSymbolicLink(Path.Combine(self, "cwd"), scratch.Root);
        Directory.CreateDirectory(Path.Combine(self, "fd"));
        var probe = new ProcWorkspaceSlotProcessProbe(proc);
        using var pool = scratch.Pool(processes: probe);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        probe.Scan(lease.Path, ct).Complete.ShouldBeTrue("the fixture can read every entry before adding the unreadable process");

        // A live /proc entry whose cwd cannot be read. A missing cwd is harmless only for an exited process.
        var unreadable = Directory.CreateDirectory(Path.Combine(proc, int.MaxValue.ToString())).FullName;
        File.WriteAllText(Path.Combine(unreadable, "stat"), $"{int.MaxValue} (fixture) S");

        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA), ct)).Outcome.ShouldBe("deferred");

        var held = pool.Ledger().Slot(lease.SlotId).ShouldNotBeNull();
        (held.State, held.TaskId, held.LeaseGeneration, held.Path)
            .ShouldBe((WorkspaceSlotStates.Leased, (Guid?)TaskA, lease.Generation, lease.Path));
        held.Detail.ShouldBe("scan incomplete");
        Directory.Exists(lease.Path).ShouldBeTrue();
    }

    // Each number is how many folders the slot still had when the probe ran. The clean's own two scans are the last
    // full one and the first empty one; the others are the callers' checks, which run before and after the clean.
    [Test]
    [Arguments("cold reset", 1, 1)]
    [Arguments("cold lease", 1, 1)]
    [Arguments("release", 2, 2)]
    [Arguments("trim", 1, 1)]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task Scan_count_does_not_depend_on_the_number_of_folders(string route, int before, int after, CancellationToken ct)
    {
        foreach (var folders in new[] { 1, Many })
        {
            using var slot = await Slot.CreateAsync(folders, ct, leased: route == "release");
            slot.Probe.Seen.Clear();
            var cleaning = new List<int>();
            slot.Pool.BeforeCandidate = _ => cleaning.Add(slot.Probe.Seen.Count);

            await slot.RunAsync(route, ct);

            slot.Remaining().ShouldBe(0, route);
            slot.Probe.Seen.ShouldBe(
                [.. Enumerable.Repeat(folders, before + 1), .. Enumerable.Repeat(0, after + 1)], route + " with " + folders);
            cleaning.ShouldBe(Enumerable.Repeat(before + 1, folders), "no scan between two folders");
        }
    }

    [Test]
    public async Task Nothing_to_delete_keeps_the_callers_scans(CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(0, ct);
        slot.Probe.Seen.Clear();
        (await slot.ColdResetAsync(ct)).ShouldBe("cold_reset");
        slot.Probe.Seen.Count.ShouldBe(2, "the preflight and the free check");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task A_holder_at_the_first_scan_deletes_nothing(CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(Many, ct);
        var tree = Tree(slot.Path);
        slot.Probe.Script(Clear, Held);

        (await slot.ColdResetAsync(ct)).ShouldBe("quarantined");

        Tree(slot.Path).ShouldBe(tree);
        slot.ShouldBeQuarantined("clean: lingering: pid=4242");
        await slot.ShouldNeverBeLeasedAsync(ct);
    }

    // Only the clean's last scan sees this process. It is gone before the free check that follows a good clean.
    [Test]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task A_holder_at_the_last_scan_quarantines_the_slot(CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(Many, ct);
        slot.Probe.Script(Clear, Clear, Held);

        (await slot.ColdResetAsync(ct)).ShouldBe("quarantined");

        slot.Remaining().ShouldBe(0, "every folder was deleted before the last scan");
        slot.ShouldBeQuarantined("clean: lingering: pid=4242");
        await slot.ShouldNeverBeLeasedAsync(ct);
    }

    // A cold reset has no retry. The first scan leaves every folder, the last one finds none.
    [Test]
    [Arguments("first", Many)]
    [Arguments("last", 0)]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task An_incomplete_scan_quarantines_a_cold_reset(string point, int remaining, CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(Many, ct);
        if (point == "first") slot.Probe.Script(Clear, Incomplete);
        else slot.Probe.Script(Clear, Clear, Incomplete);

        (await slot.ColdResetAsync(ct)).ShouldBe("quarantined");

        slot.Remaining().ShouldBe(remaining);
        slot.ShouldBeQuarantined("clean: lingering: scan incomplete");
        await slot.ShouldNeverBeLeasedAsync(ct);
    }

    // CARD-2403. A release shares two retries over all its scans; the third incomplete one quarantines.
    [Test]
    [Arguments("first", 2, "released")]
    [Arguments("last", 2, "released")]
    [Arguments("first", 3, "quarantined")]
    [Arguments("last", 3, "quarantined")]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task A_release_retries_an_incomplete_scan_twice(string point, int misses, string outcome, CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(Many, ct, leased: true);
        (await slot.ColdResetAsync(ct)).ShouldBe("pending");
        slot.Probe.Script([.. Enumerable.Repeat(Clear, point == "first" ? 2 : 3), .. Enumerable.Repeat(Incomplete, misses)]);

        (await Release(slot.Pool, slot.Lease, TaskA)).Outcome.ShouldBe(outcome);

        if (outcome == "released")
        {
            slot.Remaining().ShouldBe(0);
            slot.Row().State.ShouldBe(WorkspaceSlotStates.Free);
            slot.Row().Path.ShouldBe(slot.Path);
            return;
        }
        slot.Remaining().ShouldBe(point == "first" ? Many : 0);
        slot.ShouldBeQuarantined("clean: lingering: scan incomplete");
        await slot.ShouldNeverBeLeasedAsync(ct);
    }

    // A settled release whose reset meets a process keeps the lease's proof: the process only delays the removal. "older
    // runner" is the row as runners before this one wrote it, without the lease generation.
    [Test]
    [MatrixDataSource]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task A_holder_during_the_reset_never_drops_the_branch_check(
        [Matrix("before the clean", "first", "last", "last, incomplete", "last, older runner", "direct")] string point,
        [Matrix(true, false)] bool published, CancellationToken ct)
    {
        using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep", "120") { UseShellExecute = false })!;
        try
        {
            using var slot = await Slot.CreateAsync(2, ct, leased: true, direct: point == "direct");
            (point == "direct" ? await slot.DirectColdResetAsync(ct) : await slot.ColdResetAsync(ct)).ShouldBe("pending");
            var scans = point switch { "before the clean" => 1, "first" or "direct" => 2, _ => 3 };
            slot.Probe.Script([.. Enumerable.Repeat(Clear, scans),
                new(point != "last, incomplete", [new WorkspaceSlotHolder(holder.Id, "fixture", "cwd")])]);

            (await slot.Pool.ReleaseAsync(new(slot.Lease.SlotId, slot.Lease.Generation, TaskA, TaskSettled: true), ct))
                .Outcome.ShouldBe("quarantined");

            slot.Remaining().ShouldBe(point.StartsWith("last", StringComparison.Ordinal) ? 0 : 2);
            var row = slot.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            (row.Class, row.Reason, row.Branch).ShouldBe(("filesystem", "reset", BranchA));
            row.Error.ShouldContain("pid=" + holder.Id);
            row.SettledLeaseGeneration.ShouldBe(slot.Lease.Generation, "the holder does not change what a removal must prove");
            if (point == "last, older runner")
                slot.ForgetLeaseGeneration();
            if (!published)
                ScratchGit.SetRef(slot.Scratch.Clone, "refs/heads/" + BranchA,
                    ScratchGit.CommitOnTreeOf(slot.Scratch.Clone, slot.Scratch.ShaA, "only copy", "slot-scan"));

            using var restarted = slot.Restart();
            await restarted.StartAsync(ct);
            restarted.Ledger().QuarantinedDirectories.Single().LastAutoCheckAt.ShouldBeNull("the holder still runs");

            holder.Kill();
            await holder.WaitForExitAsync(ct);
            slot.Scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await restarted.MaintainAsync(ct);

            row = restarted.Ledger().QuarantinedDirectories.Single();
            row.Outcome.ShouldBe(published ? "removed: automatic settled-task recheck" : "automatic: unpushed_or_history_unknown");
            row.IsOpen.ShouldBe(!published);
            Directory.Exists(slot.Path).ShouldBe(!published);
        }
        finally
        {
            if (!holder.HasExited) holder.Kill();
        }
    }

    // The operator's release reads the same row, so an older runner's row must not hide the task branch from it either.
    [Test]
    [MatrixDataSource]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task An_operator_release_of_an_older_runners_row_checks_the_task_branch(
        [Matrix("Pushed", "Removed")] string disposition, [Matrix(true, false)] bool published, CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(2, ct, leased: true);
        (await slot.ColdResetAsync(ct)).ShouldBe("pending");
        slot.Probe.Script(Clear, Clear, Clear, Held);
        (await slot.Pool.ReleaseAsync(new(slot.Lease.SlotId, slot.Lease.Generation, TaskA, TaskSettled: true), ct))
            .Outcome.ShouldBe("quarantined");
        slot.ForgetLeaseGeneration();
        if (!published)
            ScratchGit.SetRef(slot.Scratch.Clone, "refs/heads/" + BranchA,
                ScratchGit.CommitOnTreeOf(slot.Scratch.Clone, slot.Scratch.ShaA, "only copy", "slot-scan"));
        var row = slot.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();

        var answer = await slot.Pool.ReleaseQuarantineAsync(new(row.DirId, disposition, "fixture"), ct);

        answer.Outcome.ShouldBe(published ? "removed" : "refused", answer.Detail);
        Directory.Exists(slot.Path).ShouldBe(!published);
    }

    // The owner stamp of an older runner's row decides whether the task branch is checked. A read that fails for a
    // moment proves nothing, so that attempt removes nothing and the next one decides.
    [Test]
    [MatrixDataSource]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task An_older_runners_row_waits_when_its_owner_cannot_be_read(
        [Matrix("automatic", "Pushed", "Removed")] string release, [Matrix(true, false)] bool published, CancellationToken ct)
    {
        using var slot = await Slot.CreateOlderRunnersRowAsync(published, ct);
        var failures = 0;
        slot.Pool.ReadingOwnerStamp = path =>
        {
            if (path == slot.Path && failures++ == 0)
                throw new IOException("one failed read");
        };

        (await slot.ReleaseQuarantineAsync(release, ct)).ShouldEndWith(": identity");

        failures.ShouldBe(1, "the attempt ends with the failed read");
        slot.Quarantine().IsOpen.ShouldBeTrue();
        slot.Quarantine().SettledLeaseGeneration.ShouldBeNull();
        Directory.Exists(slot.Path).ShouldBeTrue();

        var second = await slot.ReleaseQuarantineAsync(release, ct);
        if (published)
            second.ShouldStartWith("removed");
        else
        {
            second.ShouldNotStartWith("removed");
            second.ShouldNotEndWith(": identity");
        }
        slot.Quarantine().IsOpen.ShouldBe(!published);
        Directory.Exists(slot.Path).ShouldBe(!published);
    }

    // A stamp that names no complete lease leaves the owner unknown. Only a stamp for another task, or the one of a
    // directory that was never leased, proves that the row's task had no lease here: then HEAD alone is checked.
    [Test]
    [Arguments("not JSON", """{"slotId":""", false)]
    [Arguments("no generation", """{"slotId":"ID","directoryGeneration":DIR,"taskId":"TASK"}""", false)]
    [Arguments("generation as text", """{"slotId":"ID","directoryGeneration":DIR,"taskId":"TASK","leaseGeneration":"1"}""", false)]
    [Arguments("generation 0", """{"slotId":"ID","directoryGeneration":DIR,"taskId":"TASK","leaseGeneration":0}""", false)]
    [Arguments("no task", """{"slotId":"ID","directoryGeneration":DIR,"leaseGeneration":1}""", false)]
    [Arguments("task null", """{"slotId":"ID","directoryGeneration":DIR,"taskId":null,"leaseGeneration":1}""", false)]
    [Arguments("empty task", """{"slotId":"ID","directoryGeneration":DIR,"taskId":"00000000-0000-0000-0000-000000000000","leaseGeneration":1}""", false)]
    [Arguments("other task, no generation", """{"slotId":"ID","directoryGeneration":DIR,"taskId":"OTHER"}""", false)]
    [Arguments("other task", """{"slotId":"ID","directoryGeneration":DIR,"taskId":"OTHER","leaseGeneration":1}""", true)]
    [Arguments("never leased", """{"slotId":"ID","directoryGeneration":DIR,"taskId":null,"leaseGeneration":0}""", true)]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task Only_a_proven_other_owner_makes_an_older_runners_row_unsettled(string shape, string stamp, bool unsettled,
        CancellationToken ct)
    {
        _ = shape;
        using var slot = await Slot.CreateOlderRunnersRowAsync(published: false, ct);
        var admin = File.ReadAllText(slot.Path + "/.git").Trim()["gitdir: ".Length..];
        File.WriteAllText(RunnerWorkspaceBindingStore.OwnerStampPath(admin), stamp.Replace("ID", slot.Lease.SlotId, StringComparison.Ordinal)
            .Replace("DIR", slot.Quarantine().DirectoryGeneration.ToString(), StringComparison.Ordinal)
            .Replace("TASK", TaskA.ToString("D"), StringComparison.Ordinal)
            .Replace("OTHER", TaskB.ToString("D"), StringComparison.Ordinal));

        var answer = await slot.ReleaseQuarantineAsync("automatic", ct);

        answer.ShouldBe(unsettled ? "removed: automatic settled-task recheck" : "automatic: identity");
        Directory.Exists(slot.Path).ShouldBe(!unsettled);
        if (!unsettled)
            (await slot.ReleaseQuarantineAsync("Pushed", ct)).ShouldBe("refused: identity");
    }

    // The fence between the two scans is the slot's state: a lease takes only a Free slot.
    [Test]
    [Arguments("waits")]
    [Arguments("elsewhere")]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task A_lease_during_the_clean_does_not_get_the_slot(string result, CancellationToken ct)
    {
        using var slot = await Slot.CreateAsync(Many, ct);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slot.Pool.WaitingForRelease = () => waiting.TrySetResult();
        Task<WorkspaceSlotLease>? lease = null;
        var scansAtLease = 0;
        slot.Pool.BeforeCandidate = _ =>
        {
            if (lease is not null) return;
            scansAtLease = slot.Probe.Seen.Count;
            lease = Task.Run(() => slot.Pool.LeaseAsync(slot.Scratch.RequestB(), ct), ct);
            waiting.Task.Wait(ct);
            slot.Row().State.ShouldBe(WorkspaceSlotStates.ColdResetting);
            if (result == "elsewhere")
            {
                slot.Scratch.Clock.Advance(TimeSpan.FromSeconds(slot.Pool.Settings.OverflowWaitSeconds));
                lease.Wait(ct);
                lease.Result.Path.ShouldNotBe(slot.Path);
            }
            lease.IsCompleted.ShouldBe(result == "elsewhere");
        };
        slot.Probe.Seen.Clear();

        (await slot.ColdResetAsync(ct)).ShouldBe("cold_reset");

        scansAtLease.ShouldBe(2, "the lease came after the first scan of the clean");
        var taken = await lease!;
        slot.Remaining().ShouldBe(0);
        if (result == "waits") taken.Path.ShouldBe(slot.Path);
        else slot.Row().State.ShouldBe(WorkspaceSlotStates.Free);
        slot.Pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    // Do not remove these scans: POST /sessions on a direct runner checks neither the slot state nor its lock.
    [Test]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task A_direct_runner_scans_before_every_folder(CancellationToken ct)
    {
        const int folders = 6;
        using var slot = await Slot.CreateAsync(folders, ct, direct: true);
        slot.Probe.Seen.Clear();
        (await slot.DirectColdResetAsync(ct)).ShouldBe("cold_reset");
        slot.Probe.Seen.ShouldBe([folders, 6, 5, 4, 3, 2, 1, 0]);

        using var held = await Slot.CreateAsync(folders, ct, direct: true);
        held.Probe.Script(Clear, Clear, Clear, Held);
        (await held.DirectColdResetAsync(ct)).ShouldBe("quarantined");
        held.Remaining().ShouldBe(folders - 2, "a holder stops the clean at the next folder");
        held.ShouldBeQuarantined("clean: lingering: pid=4242");
    }

    private sealed class Slot : IDisposable
    {
        private readonly Guid _store = Guid.NewGuid();
        private readonly RunnerWorkspaceService _service;
        private WorkspaceSlotLeaseRequest _request = null!;
        private bool _direct;
        internal readonly C0824SlotScratch Scratch = Create();
        internal readonly Probe Probe = new();
        internal readonly RunnerWorkspaceSlotPool Pool;
        internal WorkspaceSlotLease Lease = null!;
        internal string Path => Lease.Path;

        private Slot()
        {
            _service = Scratch.Service();
            Pool = Scratch.Pool(Settings(settings =>
            {
                settings.PoolDiskBudgetGiB = 200;
            }), service: _service, processes: Probe);
        }

        internal static async Task<Slot> CreateAsync(int folders, CancellationToken ct, bool leased = false, bool direct = false)
        {
            var slot = new Slot();
            slot._request = slot.Scratch.RequestA();
            slot._direct = direct;
            if (direct)
            {
                slot.Pool.OpenDirect(() => slot._store);
                slot._service.BindRecipient("desktop", slot._store);
                slot._request = slot._request with { BoundAttempt = 1 };
            }
            slot.Lease = await slot.Pool.LeaseAsync(slot._request, ct);
            for (var i = 0; i < folders; i++)
                Plant(slot.Path, "src/P" + i + "/bin/Debug/a.dll", "output");
            if (!leased)
                (await Release(slot.Pool, slot.Lease, TaskA)).Outcome.ShouldBe("released");
            slot.Remaining().ShouldBe(folders);
            slot.Probe.Count = slot.Remaining;
            return slot;
        }

        /// <summary>A settled release that met a process, now gone, in the row an older runner wrote for it.</summary>
        internal static async Task<Slot> CreateOlderRunnersRowAsync(bool published, CancellationToken ct)
        {
            var slot = await CreateAsync(2, ct, leased: true);
            (await slot.ColdResetAsync(ct)).ShouldBe("pending");
            using var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("true") { UseShellExecute = false })!;
            await holder.WaitForExitAsync(ct);
            slot.Probe.Script(Clear, Clear, Clear, new(true, [new WorkspaceSlotHolder(holder.Id, "fixture", "cwd")]));
            (await slot.Pool.ReleaseAsync(new(slot.Lease.SlotId, slot.Lease.Generation, TaskA, TaskSettled: true), ct))
                .Outcome.ShouldBe("quarantined");
            slot.ForgetLeaseGeneration();
            if (!published)
                ScratchGit.SetRef(slot.Scratch.Clone, "refs/heads/" + BranchA,
                    ScratchGit.CommitOnTreeOf(slot.Scratch.Clone, slot.Scratch.ShaA, "only copy", "slot-scan"));
            return slot;
        }

        internal QuarantinedDirectoryRecord Quarantine() => Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();

        internal async Task<string> ReleaseQuarantineAsync(string release, CancellationToken ct)
        {
            if (release != "automatic")
            {
                var answer = await Pool.ReleaseQuarantineAsync(new(Quarantine().DirId, release, "fixture"), ct);
                return answer.Outcome + ": " + answer.Detail;
            }
            Scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await Pool.MaintainAsync(ct);
            return Quarantine().Outcome ?? "";
        }

        internal RunnerWorkspaceSlotPool Restart()
        {
            Pool.Dispose();
            var pool = Scratch.Pool(Pool.Settings, service: _service, processes: Probe);
            if (_direct) pool.OpenDirect(() => _store);
            return pool;
        }

        internal void ForgetLeaseGeneration()
        {
            var path = System.IO.Path.Combine(Pool.LedgerRoot, "ledger.json");
            var ledger = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            ledger["quarantinedDirectories"]![0]!["settledLeaseGeneration"] = null;
            File.WriteAllText(path, ledger.ToJsonString());
        }

        internal int Remaining() => Directory.Exists(Path + "/src")
            ? Directory.GetDirectories(Path + "/src").Count(project => File.Exists(project + "/bin/Debug/a.dll")) : 0;

        internal WorkspaceSlotRecord Row() => Pool.Ledger().Slot(Lease.SlotId)!;

        internal async Task RunAsync(string route, CancellationToken ct)
        {
            switch (route)
            {
                case "cold reset":
                    (await ColdResetAsync(ct)).ShouldBe("cold_reset");
                    break;
                case "cold lease":
                    (await Pool.LeaseAsync(Scratch.RequestB(cold: true), ct)).Path.ShouldBe(Path);
                    break;
                case "release":
                    (await ColdResetAsync(ct)).ShouldBe("pending");
                    (await Release(Pool, Lease, TaskA)).Outcome.ShouldBe("released");
                    break;
                case "trim":
                    Scratch.Disk.Physical = new PhysicalWorkspaceSlotDiskProbe();
                    Scratch.Disk.Bytes[Path] = 150 * FakeDisk.GiB;
                    await Pool.MaintainAsync(ct);
                    Row().LastResetKind.ShouldBe("trim");
                    break;
            }
        }

        internal async Task<string> ColdResetAsync(CancellationToken ct) => (await Pool.ColdResetAsync(
            new(Guid.NewGuid(), [Lease.SlotId], false, "operator", "fixture"), ct)).Slots.ShouldHaveSingleItem().Outcome;

        internal async Task<string> DirectColdResetAsync(CancellationToken ct) => (await Pool.ColdResetDirectAsync(
            new(Guid.NewGuid(), null, false, "operator", "fixture", [new(Lease.SlotId, Lease.Generation, _request.PreparationId)]), ct))
            .Slots.ShouldHaveSingleItem().Outcome;

        internal void ShouldBeQuarantined(string error)
        {
            var entry = Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            entry.IsOpen.ShouldBeTrue();
            entry.Path.ShouldBe(Path);
            (entry.Error ?? "").ShouldStartWith(error);
            Directory.Exists(Path).ShouldBeTrue();
            Row().Path.ShouldNotBe(Path, "the slot moved to another directory");
        }

        internal async Task ShouldNeverBeLeasedAsync(CancellationToken ct)
        {
            foreach (var lease in await Scratch.LeaseExtras(Pool, 2))
                lease.Path.ShouldNotBe(Path);
            ct.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            Pool.Dispose();
            Scratch.Dispose();
        }
    }

    /// <summary>Records how many folders are left at each scan, and answers from a script before it answers clear.</summary>
    private sealed class Probe : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        private readonly Queue<HolderScan> _script = new();
        internal List<int> Seen { get; } = [];
        internal Func<int> Count { get; set; } = () => 0;

        internal void Script(params HolderScan[] scans)
        {
            foreach (var scan in scans)
                _script.Enqueue(scan);
        }

        public HolderScan Scan(string path)
        {
            Seen.Add(Count());
            return _script.TryDequeue(out var scan) ? scan : Clear;
        }

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => throw new InvalidOperationException("holders-only fallback");
    }
}
