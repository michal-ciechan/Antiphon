using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2627. A preparation cut at "leasing" leaves its Free-picked slot in Leasing, and the next preparation's
/// RecoverForMirrorAsync settles it with no deferral. One incomplete holder scan there must not leave the
/// directory in custody/lingering for ever: the settle re-scans (D-1), and an unsettled row whose only detail
/// is an incomplete scan is rechecked with the existing unsettled-row proof (D-3).
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor, as C2546WorkspaceSlotRecoveryTests.
public sealed class C2627AbandonedSlotScanTests
{
    private static readonly HolderScan Incomplete = new(false, [], new HolderScanObservation(5000, 1, false, ""));

    [Test]
    public async Task Recovered_interrupted_lease_survives_one_incomplete_scan(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new AbandonedScan();
        var pool = scratch.Pool(processes: scans);
        var abandoned = await InterruptLease(scratch, pool, ct);
        scans.Queue.Enqueue(Incomplete);
        var before = scans.Scans;

        await pool.RecoverForMirrorAsync(TaskB, ct);

        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0, OpenRows(pool));
        var slot = pool.Ledger().Slot("ws-01")!;
        slot.State.ShouldBe(WorkspaceSlotStates.Free);
        slot.Path.ShouldBe(abandoned);
        (scans.Scans - before).ShouldBeGreaterThanOrEqualTo(2);
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: off Linux the abandoned-row recheck returns protected_removal_unsupported, so the row never closes. The case remains required on Linux.")]
    public async Task Abandoned_incomplete_scan_row_is_rechecked_while_owner_is_live(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new AbandonedScan();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var (abandoned, b) = await AbandonWithOwnerLive(scratch, pool, scans, ct);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Outcome.ShouldNotBeNull();
        entry.IsOpen.ShouldBeFalse(entry.Outcome);
        entry.Disposition.ShouldBe("Pushed");
        Directory.Exists(abandoned).ShouldBeFalse();
        var owner = pool.Ledger().Slot(b.SlotId)!;
        owner.State.ShouldBe(WorkspaceSlotStates.Leased);
        owner.TaskId.ShouldBe(TaskB);
        Directory.Exists(b.Path).ShouldBeTrue();
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: off Linux the abandoned-row recheck returns protected_removal_unsupported, so the row never closes. The case remains required on Linux.")]
    public async Task Abandoned_row_with_dirt_stays_open(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new AbandonedScan();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var (abandoned, _) = await AbandonWithOwnerLive(scratch, pool, scans, ct);
        Plant(abandoned, "late.txt", "x");

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.IsOpen.ShouldBeTrue();
        entry.Outcome.ShouldBe("automatic: dirty_or_status_unknown");
        File.ReadAllText(Path.Combine(abandoned, "late.txt")).ShouldBe("x");
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    public async Task Recovered_scan_naming_a_pid_is_never_rechecked(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new AbandonedScan();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var abandoned = await InterruptLease(scratch, pool, ct);
        // CARD-2688: a holder that is gone is rechecked, so the named holder is this live process.
        scans.Queue.Enqueue(new HolderScan(false, [new WorkspaceSlotHolder(Environment.ProcessId, "claude", "cwd")]));

        await pool.RecoverForMirrorAsync(TaskB, ct);
        scans.Default = new HolderScan(true, []);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(abandoned);
        entry.IsOpen.ShouldBeTrue();
        entry.Error.ShouldContain("pid=" + Environment.ProcessId);
        entry.Outcome.ShouldBeNull();
        Directory.Exists(abandoned).ShouldBeTrue();
        scans.UnlinkScans.ShouldBe(0);
    }

    /// <summary>A leases and releases ws-01; B picks the Free ws-01 and is cut at "leasing".</summary>
    private static async Task<string> InterruptLease(C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, CancellationToken ct)
    {
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        pool.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
        pool.PhaseCut = cut =>
        {
            if (cut == "leasing")
                throw new InvalidOperationException("cut");
        };
        await Should.ThrowAsync<InvalidOperationException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
        pool.PhaseCut = null;
        var slot = pool.Ledger().Slot("ws-01")!;
        slot.State.ShouldBe(WorkspaceSlotStates.Leasing);
        slot.TaskId.ShouldBe(TaskB);
        slot.Path.ShouldBe(a.Path);
        return slot.Path;
    }

    /// <summary>Recovery under an always-incomplete scan opens the row; then the owner leases elsewhere.</summary>
    private static async Task<(string Abandoned, WorkspaceSlotLease Owner)> AbandonWithOwnerLive(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, AbandonedScan scans, CancellationToken ct)
    {
        var abandoned = await InterruptLease(scratch, pool, ct);
        scans.Default = Incomplete;
        await pool.RecoverForMirrorAsync(TaskB, ct);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.Path.ShouldBe(abandoned);
        row.Class.ShouldBe("custody");
        row.Reason.ShouldBe("lingering");
        row.SettledLeaseGeneration.ShouldBeNull();
        row.TaskId.ShouldBe(TaskB);
        row.Error.ShouldContain("scan incomplete");
        row.Error.ShouldNotContain("pid=");
        Directory.Exists(abandoned).ShouldBeTrue();

        scans.Default = new HolderScan(true, []);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldNotBe(abandoned);
        return (abandoned, b);
    }

    private static string OpenRows(RunnerWorkspaceSlotPool pool) =>
        string.Join(" | ", pool.Ledger().QuarantinedDirectories.Where(entry => entry.IsOpen).Select(entry =>
            entry.Class + "/" + entry.Reason + " " + entry.Path + " " + entry.Error));

    /// <summary>Scripted results first, then <see cref="Default"/>. Unlink scans are complete and empty.</summary>
    private sealed class AbandonedScan : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        public Queue<HolderScan> Queue { get; } = new();
        public HolderScan Default { get; set; } = new(true, []);
        public int Scans { get; private set; }
        public int UnlinkScans { get; private set; }

        public HolderScan Scan(string path) => Scan(path, CancellationToken.None);

        public HolderScan Scan(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Scans++;
            return Queue.Count > 0 ? Queue.Dequeue() : Default;
        }

        public HolderScan ScanForUnlink(string path, CancellationToken ct)
        {
            UnlinkScans++;
            return new HolderScan(true, []);
        }

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }
}
