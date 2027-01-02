using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.GitInProcess;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Win32Exception = System.ComponentModel.Win32Exception;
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
            outside.ShouldBeFalse("the mount read must not give up the mutation gate");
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
    [Arguments("plain")]
    [Arguments("link")]
    [Arguments("mounted")]
    public async Task Native_slot_release(string kind, CancellationToken ct)
    {
        var scratch = Fixture();
        string? attached = null;
        try
        {
            using var pool = scratch.Pool();
            var a = await pool.LeaseAsync(scratch.RequestA(), ct);
            Plant(a.Path, "a.log");
            var nested = a.Path + "/nested";
            // DirectoryLink creates a junction on Windows without elevation.
            var target = scratch.Root + "/target";
            if (kind == "link")
            {
                Plant(target, "kept");
                Directory.CreateDirectory(a.Path + "/bin");
            }
            using var link = kind == "link" ? DirectoryLink.TryCreate(a.Path + "/bin/link", target) : null;
            if (kind == "link")
            {
                link.ShouldNotBeNull();
                File.ReadAllText(link.Path + "/kept").ShouldBe("x");
            }
            if (kind == "mounted")
            {
                // Only an explicitly supplied disposable test volume may be attached here.
                if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("ANTIPHON_TEST_SLOT_VOLUME") is { } volume)
                {
                    var folder = Directory.CreateDirectory(nested).FullName + "\\";
                    if (!SetVolumeMountPointW(folder, volume)) throw new Win32Exception();
                    attached = folder;
                    DirectoryLink.IsLink(nested).ShouldBeTrue();
                    WorktreeMounts.Read(scratch.Worktrees).Refusal(a.Path)
                        .ShouldBe("no_follow_mount: " + nested, StringCompareShould.IgnoreCase);
                    Console.WriteLine("Mounted a disposable Windows volume");
                }
                else
                {
                    Console.WriteLine("Mount supplied by the seam only");
                    pool.ReadMounts = () => [nested];
                }
            }

            var response = await Release(pool, a, TaskA);
            if (kind == "mounted")
            {
                response.Outcome.ShouldBe("quarantined");
                pool.Ledger().QuarantinedDirectories.Single().Error.ShouldBe("no_follow_mount: " + nested, StringCompareShould.IgnoreCase);
                File.ReadAllText(a.Path + "/a.log").ShouldBe("x");
            }
            else if (kind == "link" && !OperatingSystem.IsLinux())
            {
                // CARD-2943: any link sets a slot aside there, also in kept output.
                response.Outcome.ShouldBe("quarantined");
                pool.Ledger().QuarantinedDirectories.Single().Error.ShouldBe("nested_unknown: bin/link is a link");
                File.ReadAllText(target + "/kept").ShouldBe("x");
            }
            else
            {
                response.Outcome.ShouldBe("released");
                pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
                File.Exists(a.Path + "/a.log").ShouldBeFalse();
                if (kind == "link") File.ReadAllText(target + "/kept").ShouldBe("x");
            }
            ReportStarts(scratch);
        }
        finally
        {
            // Never run recursive fixture cleanup through a mount that failed to detach.
            if (attached is not null && !DeleteVolumeMountPointW(attached)) throw new Win32Exception();
            scratch.Dispose();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetVolumeMountPointW(string folder, string volume);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteVolumeMountPointW(string folder);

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
    [Arguments("initial")]
    [Arguments("late")]
    [Arguments("unreadable")]
    public async Task Accepting_loss_does_not_authorize_removing_a_mount(string when, CancellationToken ct)
    {
        using var scratch = Fixture();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "untracked");
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        var mount = a.Path + "/untracked";
        var removing = false;
        pool.PhaseCut = phase => removing |= phase == "before-quarantine-removal";
        pool.ReadMounts = () =>
        {
            if (!removing && when != "initial") return [];
            if (when == "unreadable") throw new Win32Exception(5);
            return [mount];
        };

        var removal = await pool.ReleaseQuarantineAsync(new(row.DirId, "AcceptLoss", "fixture"), ct);

        removal.Outcome.ShouldBe("refused");
        removal.Detail.ShouldBe(when == "unreadable" ? "no_follow_mount_unknown: " + a.Path : "no_follow_mount: " + mount);
        File.ReadAllText(mount).ShouldBe("x");
        removing.ShouldBe(when != "initial");
        File.Exists(pool.RetainedRoot + "/quarantine/" + row.DirId + "/untracked/untracked").ShouldBe(removing);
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
        WorktreeMounts table = WorktreeMounts.Read(scratch.Worktrees);
        var refusal = table.Refusal(a.Path);
        Console.WriteLine("Mount snapshot and lookup ms={0:F4}", Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        refusal.ShouldBeNull();
        (await restarted.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldNotBe(a.Path);
        ReportStarts(scratch);
    }
}
