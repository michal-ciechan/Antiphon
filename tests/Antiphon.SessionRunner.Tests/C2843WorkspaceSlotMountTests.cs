using System.Diagnostics;
using Antiphon.GitInProcess;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor, as for NamedSlotColdResetTests.
public sealed class C2843WorkspaceSlotMountTests
{
    private static C0824SlotScratch Fixture()
    {
        var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        return scratch;
    }

    private static void ReportStarts(C0824SlotScratch scratch) =>
        Console.WriteLine("Git starts including helpers=" + File.ReadLines(scratch.GitTrace!)
            .Count(line => line.Contains("\"event\":\"version\"")));

    [Test]
    [Arguments("/nested/data")]
    [Arguments("/nested/data/only file")]
    [Arguments("")]
    public async Task Release_preserves_every_name_and_rehomes_only_the_mounted_slot(string suffix, CancellationToken ct)
    {
        using var scratch = Fixture();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "nested/data/only file");
        Plant(a.Path, "a.log");
        var before = Tree(a.Path);
        var mount = a.Path + suffix;
        var outside = false;
        var reads = 0;
        pool.ReadMounts = () =>
        {
            outside.ShouldBeTrue("the dispatcher must lend its mutation gate");
            reads++;
            return [mount];
        };

        var response = await pool.ReleaseAsync(new(a.SlotId, a.Generation, TaskA), async work =>
        {
            outside = true;
            try { await work(); }
            finally { outside = false; }
        }, ct);

        Tree(a.Path).ShouldBe(before);
        response.Outcome.ShouldBe("quarantined");
        reads.ShouldBe(1);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.Path.ShouldBe(a.Path);
        row.Reason.ShouldContain(mount);
        row.Error.ShouldBe("no_follow_mount: " + mount);
        row.Locked.ShouldBeTrue();
        pool.Ledger().Slot(a.SlotId)!.Path.ShouldNotBe(a.Path);
        scratch.Disk.Measured.ShouldNotContain(a.Path);
        ReportStarts(scratch);
    }

    [Test]
    public async Task A_sibling_mount_does_not_block_a_warm_release(CancellationToken ct)
    {
        using var scratch = Fixture();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "bin/output");
        Plant(a.Path, "nested/discard");
        pool.ReadMounts = () => [scratch.Worktrees, a.Path + "-d2/nested"];

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        File.ReadAllText(a.Path + "/bin/output").ShouldBe("x");
        Directory.Exists(a.Path + "/nested").ShouldBeFalse();
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        ReportStarts(scratch);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Mounted_output_survives_free_slot_cleanup(bool lease, CancellationToken ct)
    {
        using var scratch = Fixture();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        Plant(a.Path, "bin/output");
        var mount = a.Path + "/bin";
        pool.ReadMounts = () => [mount];

        if (lease)
            (await pool.LeaseAsync(scratch.RequestB(cold: true), ct)).Path.ShouldNotBe(a.Path);
        else
            (await pool.ColdResetAsync(new(Guid.NewGuid(), [a.SlotId], false, "op", "cold"), ct))
                .Slots.ShouldHaveSingleItem().Outcome.ShouldBe("quarantined");

        File.ReadAllText(a.Path + "/bin/output").ShouldBe("x");
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Error.ShouldContain(mount);
        ReportStarts(scratch);
    }

    [Test]
    public async Task Accepting_loss_does_not_authorize_removing_a_mount(CancellationToken ct)
    {
        using var scratch = Fixture();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "untracked");
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        var mount = a.Path + "/untracked";
        pool.ReadMounts = () => [mount];

        var removal = await pool.ReleaseQuarantineAsync(new(row.DirId, "AcceptLoss", "fixture"), ct);

        File.ReadAllText(mount).ShouldBe("x");
        removal.Outcome.ShouldBe("refused");
        removal.Detail.ShouldBe("no_follow_mount: " + mount);
        pool.Ledger().QuarantinedDirectories.Single().IsOpen.ShouldBeTrue();
        File.Exists(Path.Combine(GitDir(a.Path), "locked")).ShouldBeTrue();
        ReportStarts(scratch);
    }

    [Test]
    public async Task Restart_refuses_an_unreadable_mount_table_then_admits_another_task(CancellationToken ct)
    {
        using var scratch = Fixture();
        using var first = scratch.Pool();
        var a = await first.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "a.log");
        first.PhaseCut = phase =>
        {
            if (phase == "releasing") throw new OperationCanceledException();
        };
        await Should.ThrowAsync<OperationCanceledException>(() => Release(first, a, TaskA));

        using RunnerWorkspaceSlotPool restarted = scratch.Pool();
        restarted.ReadMounts = () => throw new IOException("unavailable");
        await restarted.RecoverAsync(null, ct);
        File.ReadAllText(a.Path + "/a.log").ShouldBe("x");
        restarted.Ledger().QuarantinedDirectories.Single().Reason.ShouldBe("no_follow_mount_unknown: " + a.Path);

        restarted.ReadMounts = null;
        var start = Stopwatch.GetTimestamp();
        WorktreeMounts table = await restarted.CaptureMountsAsync(null);
        var refusal = table.Refusal(a.Path);
        Console.WriteLine("Mount snapshot and lookup ms={0:F4}", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        refusal.ShouldBeNull();
        (await restarted.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldNotBe(a.Path);
        ReportStarts(scratch);
    }
}
