using Antiphon.SessionRunner.Contracts;
using LibGit2Sharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor, as for C2627AbandonedSlotScanTests.
public sealed class C2541QuarantineAutoReleaseTests
{
    private const string Report = ".antiphon/reports/r.md";
    private const string AutoRelease = "PhoneHome:WorkspaceSlots:AutoReleaseVerifiedQuarantines";
    private const string Limit = "PhoneHome:WorkspaceSlots:MaxQuarantinedDirectories";

    [Test]
    public async Task Default_limit_admits_a_fifth_open_quarantine(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(settings => settings.MaxRehomesPerSlotPerDay = 10));
        for (var i = 0; i < 5; i++)
            await QuarantineOnCleanAsync(scratch, pool, ct);
        pool.Ledger().QuarantinedDirectories.Count(row => row.IsOpen).ShouldBe(5);

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);

        AssertLeased(pool, b);
        var maximum = new PhoneHomeWorkspaceSlotSettings().MaxQuarantinedDirectories;
        maximum.ShouldBe(100);
        new WorkspaceSlotPoolSummary(100, maximum).Degraded.ShouldBeFalse();
        new WorkspaceSlotPoolSummary(101, maximum).Degraded.ShouldBeTrue();
    }

    [Test]
    public async Task Settled_verified_quarantine_auto_releases_without_scheduled_execution(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        var defaults = new Dictionary<string, string?> { ["PhoneHome:WorkspaceSlots:Enabled"] = "true" };
        defaults.ContainsKey(AutoRelease).ShouldBeFalse();
        defaults.ContainsKey(Limit).ShouldBeFalse();
        using RunnerWorkspaceSlotPool pool = scratch.Pool(Bind(defaults), processes: scans);
        pool.Settings.ScheduledExecute.ShouldBeFalse();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(a, pool, scans, ct);
        Plant(a.Path, Report, "after quarantine");

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var state = pool.Ledger();
        var row = state.QuarantinedDirectories.ShouldHaveSingleItem();
        if (!OperatingSystem.IsLinux())
        {
            AssertUnsupported(row);
            return;
        }
        row.Outcome.ShouldBe("removed: automatic settled-task recheck");
        row.IsOpen.ShouldBeFalse();
        row.Disposition.ShouldBe("Pushed");
        row.AutoRemovalStarted.ShouldBeTrue();
        Directory.Exists(a.Path).ShouldBeFalse();
        var retained = Path.Combine(pool.RetainedRoot, TaskA.ToString("N"), a.Generation.ToString(), Report);
        File.ReadAllText(retained).ShouldBe("after quarantine");
        pool.Settings.MaxQuarantinedDirectories.ShouldBe(100);
        state.Attention.Where(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(row.DirId);
    }

    [Test]
    public async Task Reset_quarantine_opened_under_new_lessee_auto_releases(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await QuarantineDuringLeaseAsync(scratch, pool, scans, a, false, ct);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertLeased(pool, b);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        if (!OperatingSystem.IsLinux())
        {
            AssertUnsupported(row);
            return;
        }
        row.Outcome.ShouldBe("removed: automatic settled-task recheck");
        row.Disposition.ShouldBe("Pushed");
        row.IsOpen.ShouldBeFalse();
        Directory.Exists(a.Path).ShouldBeFalse();
    }

    [Test]
    public async Task Unverified_new_lessee_reset_row_is_held(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await QuarantineDuringLeaseAsync(scratch, pool, scans, a, false, ct);
        Plant(a.Path, "late.txt", "only copy");

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertLeased(pool, b);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        Directory.Exists(a.Path).ShouldBeTrue();
        File.ReadAllText(Path.Combine(a.Path, "late.txt")).ShouldBe("only copy");
        row.AutoRemovalStarted.ShouldBeFalse();
        row.Outcome.ShouldBe(OperatingSystem.IsLinux()
            ? "automatic: dirty_or_status_unknown" : "automatic: protected_removal_unsupported");
    }

    [Test]
    public async Task C2624_Verified_reset_closes_after_replacement_settles(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var (reset, replacement) = await SettleReplacementAsync(scratch, pool, scans, ct);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var state = pool.Ledger();
        var row = AssertSameResetAndFreeSlot(state, reset, replacement);
        if (!OperatingSystem.IsLinux())
        {
            AssertUnsupported(row);
            return;
        }
        row.Outcome.ShouldBe("removed: automatic settled-task recheck");
        row.Disposition.ShouldBe("Pushed");
        row.ClosedAt.ShouldBe(scratch.Clock.GetUtcNow());
        Directory.Exists(reset.Path).ShouldBeFalse();
        state.Attention.Where(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(reset.DirId);
    }

    [Test]
    public async Task C2624_Unpublished_reset_survives_replacement_settlement(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var (reset, replacement) = await SettleReplacementAsync(scratch, pool, scans, ct);
        var file = Path.Combine(reset.Path, "only.txt");
        var bytes = Guid.NewGuid().ToByteArray();
        File.WriteAllBytes(file, bytes);
        using (var checkout = new Repository(reset.Path))
            checkout.RetrieveStatus("only.txt").ShouldBe(FileStatus.NewInWorkdir);

        await AssertHeldAsync("automatic: dirty_or_status_unknown");

        // A clean tree still contains the only copy of this commit.
        var commit = ScratchGit.CommitPath(reset.Path, "only.txt", "only copy", "c2624");
        commit.ShouldNotBe(reset.Head);
        using (var checkout = new Repository(reset.Path))
        {
            checkout.Info.IsHeadDetached.ShouldBeTrue();
            checkout.Head.Tip.Sha.ShouldBe(commit);
            checkout.RetrieveStatus(new StatusOptions { IncludeUntracked = true }).IsDirty.ShouldBeFalse();
        }
        using (var origin = new Repository(scratch.Origin))
            origin.Lookup(new ObjectId(commit)).ShouldBeNull();

        await AssertHeldAsync("automatic: unpushed_or_history_unknown", commit);

        async Task AssertHeldAsync(string outcome, string? localCommit = null)
        {
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await pool.MaintainAsync(ct);

            var state = pool.Ledger();
            var row = AssertSameResetAndFreeSlot(state, reset, replacement);
            Directory.Exists(reset.Path).ShouldBeTrue();
            File.Exists(file).ShouldBeTrue();
            File.ReadAllBytes(file).ShouldBe(bytes);
            if (localCommit is not null)
                ScratchGit.HeadRef(reset.Path).ShouldBe(localCommit);
            row.IsOpen.ShouldBeTrue();
            row.Disposition.ShouldBeNull();
            row.AutoRemovalStarted.ShouldBeFalse();
            state.Attention.ShouldNotContain(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased);
            if (OperatingSystem.IsLinux())
                row.Outcome.ShouldBe(outcome);
            else
                AssertUnsupported(row);
            row.LastAutoCheckAt.ShouldBe(scratch.Clock.GetUtcNow());
        }
    }

    [Test]
    [Arguments(true, "--skip-worktree")]
    [Arguments(false, "--skip-worktree")]
    [Arguments(true, "--assume-unchanged")]
    [Arguments(false, "--assume-unchanged")]
    public async Task Hidden_nested_edit_holds_reset_quarantine(bool settled, string flag, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Path.Combine(a.Path, "bin", "nested");
        Git(a.Path, "clone", "-q", scratch.Origin, nested);
        Git(nested, "update-index", flag, "README.md");
        Plant(nested, "README.md", "only copy");

        if (settled)
            await QuarantineSettledAsync(a, pool, scans, ct);
        else
            await QuarantineDuringLeaseAsync(scratch, pool, scans, a, false, ct);
        var file = Path.Combine(nested, "README.md");
        File.ReadAllText(file).ShouldBe("only copy");
        Git(nested, "status", "--porcelain", "--ignore-submodules=none").ShouldBeEmpty();

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertNestedHold(pool);
        File.ReadAllText(file).ShouldBe("only copy");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Unverified_nested_index_holds_reset_quarantine(bool gitlink, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Path.Combine(a.Path, "bin", "nested");
        if (gitlink)
        {
            Git(scratch.Origin, "checkout", "-b", "with-gitlink");
            Git(scratch.Origin, "update-index", "--add", "--cacheinfo", "160000," + scratch.Base + ",child");
            Git(scratch.Origin, "commit", "-m", "unpopulated submodule");
        }
        Git(a.Path, "clone", "-q", scratch.Origin, nested);
        await QuarantineSettledAsync(a, pool, scans, ct);
        Git(nested, "status", "--porcelain", "--ignore-submodules=none").ShouldBeEmpty();
        if (gitlink)
            Git(nested, "ls-files", "--stage", "child").ShouldStartWith("160000 ");
        else
            scratch.Faults.Add(new GitFault((_, args) => args.Contains(nested) && args.Contains("ls-files"), "index unreadable"));

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertNestedHold(pool);
        File.ReadAllText(Path.Combine(nested, "README.md")).ShouldBe("c0824");
        if (!gitlink && OperatingSystem.IsLinux())
        {
            scratch.Faults.Single().Hits.ShouldBe(1);
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await pool.MaintainAsync(ct);
            pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Disposition.ShouldBe("Pushed");
            Directory.Exists(a.Path).ShouldBeFalse();
        }
    }

    private static void AssertNestedHold(RunnerWorkspaceSlotPool pool)
    {
        var state = pool.Ledger();
        var row = state.QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue(row.Outcome);
        row.Disposition.ShouldBeNull();
        row.AutoRemovalStarted.ShouldBeFalse();
        state.Attention.ShouldNotContain(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased);
        row.Outcome.ShouldBe(OperatingSystem.IsLinux()
            ? "automatic: nested_unknown" : "automatic: protected_removal_unsupported");
    }

    [Test]
    public async Task Switch_off_keeps_a_verified_quarantine(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        var empty = new Dictionary<string, string?> { [AutoRelease] = "" };
        empty[AutoRelease].ShouldBe("");
        Should.Throw<InvalidOperationException>(() => Bind(empty));
        var emptyLimit = new Dictionary<string, string?> { [Limit] = "" };
        emptyLimit[Limit].ShouldBe("");
        Should.Throw<InvalidOperationException>(() => Bind(emptyLimit));
        var configured = new Dictionary<string, string?>
        {
            ["PhoneHome:WorkspaceSlots:Enabled"] = "true",
            ["PhoneHome:WorkspaceSlots:ScheduledExecute"] = "true",
            [AutoRelease] = "false",
            [Limit] = "7",
        };
        configured[AutoRelease].ShouldBe("false");
        configured[Limit].ShouldBe("7");
        using var pool = scratch.Pool(Bind(configured), processes: scans);
        pool.Settings.ScheduledExecute.ShouldBeTrue();
        pool.Settings.MaxQuarantinedDirectories.ShouldBe(7);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(a, pool, scans, ct);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue(row.Outcome);
        Directory.Exists(a.Path).ShouldBeTrue();
        row.Outcome.ShouldBe("automatic: auto_release_disabled");
    }

    [Test]
    public async Task Low_disk_with_an_open_quarantine_refuses_lease(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        await QuarantineOnCleanAsync(scratch, pool, ct);
        scratch.Disk.Total = 1000 * FakeDisk.GiB;
        scratch.Disk.Free = 50 * FakeDisk.GiB;

        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct));

        refusal.Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
        scratch.Disk.Free = 100 * FakeDisk.GiB;
        AssertLeased(pool, await pool.LeaseAsync(scratch.RequestB(), ct));

        // A runner volume can have a different capacity from the container root.
        if (OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"))
            new PhysicalWorkspaceSlotDiskProbe().Volume("/dev/shm").TotalBytes.ShouldBe(new DriveInfo("/dev/shm").TotalSize);
    }

    [Test]
    [Arguments(0, 50, true)]
    [Arguments(100, 500, true)]
    [Arguments(99, 100, false)]
    public async Task Replacement_lease_obeys_current_quarantine_limits(int open, int freeGiB, bool refuse, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await ArmLeaseResetAsync(scratch, pool, scans, a, false);
        // Seed the previous open count without creating a hundred worktrees.
        using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
        var state = ledger.Read();
        for (var i = 0; i < open; i++)
        {
            var id = "held-" + i;
            state.QuarantinedDirectories.Add(new() { DirId = id, Path = scratch.Slot(id) });
        }
        ledger.Write(state);
        scratch.Disk.Total = 1000 * FakeDisk.GiB;
        scratch.Disk.Free = freeGiB * FakeDisk.GiB;

        if (refuse)
        {
            var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
            refusal.Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
            pool.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
            pool.Ledger().Slots.ShouldNotContain(slot => slot.TaskId == TaskB);
        }
        else
        {
            var request = scratch.RequestB();
            var b = await pool.LeaseAsync(request, ct);
            AssertLeased(pool, b);
            scratch.Disk.Free = 50 * FakeDisk.GiB;
            (await pool.LeaseAsync(request, ct)).ShouldBe(b, "a successful preparation can still replay");
        }

        var rows = pool.Ledger().QuarantinedDirectories.Where(row => row.IsOpen).ToList();
        rows.Count.ShouldBe(open + 1);
        var reset = rows.Single(row => row.Path == a.Path);
        reset.TaskId.ShouldBe(TaskB);
        (reset.Class, reset.Reason).ShouldBe(("filesystem", "reset"));
        Directory.Exists(a.Path).ShouldBeTrue();
    }

    [Test]
    public async Task Low_disk_without_quarantine_still_leases(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        scratch.Disk.Total = 1000 * FakeDisk.GiB;
        scratch.Disk.Free = 50 * FakeDisk.GiB;

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);

        b.Path.ShouldBe(a.Path);
        AssertLeased(pool, b);
    }

    [Test]
    public async Task Unsettled_reset_row_naming_a_pid_is_never_rechecked(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await QuarantineDuringLeaseAsync(scratch, pool, scans, a, true, ct);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertLeased(pool, b);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        Directory.Exists(a.Path).ShouldBeTrue();
        row.Error.ShouldContain("pid=4242");
        row.LastAutoCheckAt.ShouldBeNull();
        row.Outcome.ShouldBeNull();
    }

    private static async Task<QuarantineSnapshot?> OpenSettledAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, ResetScan scans, CancellationToken ct)
    {
        pool.Settings.ScheduledExecute.ShouldBeFalse();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(a, pool, scans, ct);
        var snapshot = QuarantineSnapshot.Capture(pool.Ledger(), a.Path, TaskA, a.Generation);
        if (OperatingSystem.IsLinux())
            return snapshot;

        await pool.StartAsync(ct);
        snapshot.AssertHeld(snapshot.Single(pool.Ledger()), "automatic: protected_removal_unsupported", scratch.Clock.GetUtcNow());
        return null;
    }

    [Test]
    public async Task C2541_Pass_cancels_refresh_wait(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } row)
            return;

        CancellationToken? observed = null;
        scans.OnScan = (_, token) =>
        {
            observed = token;
            scratch.Clock.Advance(TimeSpan.FromMilliseconds(12_825));
            return new(true, []);
        };
        var calls = scratch.Argv.Count;
        Task? pass = null;
        bool pending = false, before = false, expired = false, refreshBlocked = false;
        try
        {
            await pool.RunUnderRepositoryLockAsync(async () =>
            {
                // With no transition to recover, the first incomplete await is the repository semaphore.
                pass = pool.StartAsync(ct);
                pending = observed.HasValue && !pass.IsCompleted;
                scratch.Clock.Advance(TimeSpan.FromMilliseconds(7_174));
                before = observed.GetValueOrDefault().IsCancellationRequested;
                pending &= !pass.IsCompleted;
                scratch.Clock.Advance(TimeSpan.FromMilliseconds(1));
                expired = observed.GetValueOrDefault().IsCancellationRequested;
                if (expired)
                    await pass.WaitAsync(ct);
                refreshBlocked = scratch.Argv.Count == calls;
            }, ct);
        }
        finally
        {
            scans.OnScan = null;
            if (pass is not null)
                await pass;
        }

        (before, expired).ShouldBe((false, true));
        pending.ShouldBeTrue();
        refreshBlocked.ShouldBeTrue();
        ct.IsCancellationRequested.ShouldBeFalse();
        row.AssertHeld(row.Single(pool.Ledger()), QuarantineSnapshot.BudgetHold, scratch.Clock.GetUtcNow());
    }

    [Test]
    public async Task C2541_Pass_gives_interrupted_proof_a_full_turn(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } a)
            return;
        scratch.Clock.Advance(TimeSpan.FromSeconds(1));
        var lease = await pool.LeaseAsync(scratch.RequestB(), ct);
        scans.Arm(lease.Path, false);
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskB, TaskSettled: true), ct))
            .Outcome.ShouldBe("quarantined");
        scans.Clear();
        var b = QuarantineSnapshot.Capture(pool.Ledger(), lease.Path, TaskB, lease.Generation);

        // Model aggregate proof time at the first scan. B's final scan adds no further time.
        var start = scratch.Clock.GetUtcNow();
        var charged = new HashSet<string>();
        scans.OnScan = (path, _) =>
        {
            if (charged.Add(path))
            {
                var remaining = start.AddSeconds(20) - scratch.Clock.GetUtcNow();
                var cost = TimeSpan.FromSeconds(path == a.Worktree ? 12 : 10);
                scratch.Clock.Advance(cost < remaining ? cost : remaining);
            }
            return path == a.Worktree ? new(true, [new(42, "busy", "cwd")]) : new(true, []);
        };
        try
        {
            await pool.MaintainAsync(ct);
            var first = pool.Ledger();
            QuarantineSnapshot.NoRelease(first);
            var rows = first.QuarantinedDirectories.ToDictionary(row => row.DirId);
            a.AssertHeld(rows[a.Id], "automatic: holders", start.AddSeconds(12));
            b.AssertHeld(rows[b.Id], QuarantineSnapshot.BudgetHold, start.AddSeconds(20));

            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            start = scratch.Clock.GetUtcNow();
            charged.Clear();
            await pool.MaintainAsync(ct);
            var second = pool.Ledger();
            rows = second.QuarantinedDirectories.ToDictionary(row => row.DirId);
            b.AssertClosed(second, rows[b.Id], start.AddSeconds(10));
            a.AssertHeld(rows[a.Id], QuarantineSnapshot.BudgetHold, start.AddSeconds(20));
        }
        finally { scans.OnScan = null; }
    }

    [Test]
    public async Task C2541_Pass_stops_evidence_copy(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(Settings(settings => settings.EvidenceCapBytes = 23), processes: scans);
        if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } row)
            return;
        const string first = ".antiphon/reports/a.md", second = ".antiphon/reports/b.md";
        Plant(row.Worktree, first, "first bytes");
        Plant(row.Worktree, second, "second bytes");
        var retained = Path.Combine(pool.RetainedRoot, TaskA.ToString("N"), row.Generation.ToString());
        var copies = new List<string>();
        scratch.FileSystem.CopyFault = source =>
        {
            copies.Add(source);
            if (source == row.Worktree + "/" + first)
                scratch.Clock.Advance(TimeSpan.FromSeconds(20));
            return null;
        };
        try { await pool.StartAsync(ct); }
        finally { scratch.FileSystem.CopyFault = _ => null; }

        copies.Count.ShouldBe(1);
        copies.Single().ShouldBe(row.Worktree + "/" + first);
        File.ReadAllText(Path.Combine(retained, first)).ShouldBe("first bytes");
        File.Exists(Path.Combine(retained, second)).ShouldBeFalse();
        File.ReadAllText(Path.Combine(row.Worktree, first)).ShouldBe("first bytes");
        File.ReadAllText(Path.Combine(row.Worktree, second)).ShouldBe("second bytes");
        row.AssertHeld(row.Single(pool.Ledger()), QuarantineSnapshot.BudgetHold, scratch.Clock.GetUtcNow());

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var state = pool.Ledger();
        row.AssertClosed(state, scratch.Clock.GetUtcNow());
        File.ReadAllBytes(Path.Combine(retained, first)).ShouldBe("first bytes"u8.ToArray());
        File.Exists(Path.Combine(retained, second)).ShouldBeTrue();
        File.ReadAllBytes(Path.Combine(retained, second)).ShouldBe("second bytes"u8.ToArray());
        state.Attention.ShouldNotContain(item => item.Key == WorkspaceSlotCodes.EvidenceTruncated);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2541_Pass_resumes_proved_registration(bool replace, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        QuarantineSnapshot row;
        WorkspaceSlotLease b;
        string sibling, pointer;
        QuarantineRegistrationProof saved;
        using (var pool = scratch.Pool(processes: scans))
        {
            if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } original)
                return;
            row = original;
            b = await pool.LeaseAsync(scratch.RequestB(), ct);
            Plant(b.Path, "marker", "live B");
            sibling = GitDir(b.Path);
            pointer = File.ReadAllText(Path.Combine(sibling, "gitdir"));
            var leaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(row.Registration);
            QuarantinedDirectoryRecord? intent = null;
            var cuts = 0;
            pool.PhaseCut = phase =>
            {
                if (phase != "quarantine-removal-started") return;
                cuts++;
                intent = pool.Ledger().QuarantinedDirectories.Single();
                scratch.Clock.Advance(TimeSpan.FromSeconds(21));
            };
            try { await pool.StartAsync(ct); }
            finally { pool.PhaseCut = null; }

            cuts.ShouldBe(1);
            Path.Exists(row.Worktree).ShouldBeFalse();
            Directory.Exists(row.Registration).ShouldBeTrue();
            File.Exists(Path.Combine(row.Registration, "locked")).ShouldBeTrue();
            File.ReadAllText(Path.Combine(row.Registration, "gitdir")).ShouldBe(row.Pointer);
            intent.ShouldNotBeNull().DirId.ShouldBe(row.Id);
            intent.AutoRemovalStarted.ShouldBeTrue();
            saved = intent.AutoRemovalRegistration.ShouldNotBeNull();
            saved.Path.ShouldBe(row.Registration);
            saved.Leaf.ShouldBe(leaf);
            saved.GitDirPointer.ShouldBe(row.Pointer);
            saved.Entries.ShouldNotBeEmpty();
            AssertProofHeld(pool, QuarantineSnapshot.BudgetHold);
        }

        if (replace)
        {
            var aside = Path.Combine(scratch.Root, "original-registration");
            Directory.Move(row.Registration, aside);
            Directory.CreateDirectory(row.Registration);
            foreach (var file in Directory.EnumerateFiles(aside))
                File.Copy(file, Path.Combine(row.Registration, Path.GetFileName(file)));
            Plant(row.Registration, "only-copy", "replacement registration");
        }

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        var service = scratch.Service();
        using var restarted = new RunnerWorkspaceSlotPool(service, Settings(), 2,
            new LateTimerClock(scratch.Clock), scratch.FileSystem, scans, scratch.Disk);
        service.SlotPool = restarted;
        if (replace)
        {
            await restarted.StartAsync(ct);
            AssertProofHeld(restarted, "automatic: registration_changed");
            File.ReadAllText(Path.Combine(row.Registration, "only-copy")).ShouldBe("replacement registration");
            File.ReadAllText(Path.Combine(row.Registration, "gitdir")).ShouldBe(row.Pointer);
        }
        else
        {
            var listings = 0;
            service.GitCallForTest = _ =>
            {
                if (!Path.Exists(row.Worktree) && !Path.Exists(row.Registration))
                {
                    listings++;
                    scratch.Clock.Advance(TimeSpan.FromSeconds(20));
                }
            };
            try { await restarted.StartAsync(ct); }
            finally { service.GitCallForTest = null; }
            listings.ShouldBe(1);
            Path.Exists(row.Worktree).ShouldBeFalse();
            Path.Exists(row.Registration).ShouldBeFalse();
            AssertProofHeld(restarted, QuarantineSnapshot.BudgetHold);

            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await restarted.MaintainAsync(ct);
            var closed = scratch.Clock.GetUtcNow();
            row.AssertClosed(restarted.Ledger(), closed);
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await restarted.MaintainAsync(ct);
            row.AssertClosed(restarted.Ledger(), closed);
        }

        AssertLeased(restarted, b);
        File.ReadAllText(Path.Combine(b.Path, "marker")).ShouldBe("live B");
        File.ReadAllText(Path.Combine(sibling, "gitdir")).ShouldBe(pointer);

        void AssertProofHeld(RunnerWorkspaceSlotPool owner, string reason)
        {
            var current = row.Single(owner.Ledger());
            row.AssertHeld(current, reason, scratch.Clock.GetUtcNow(), started: true);
            var proof = current.AutoRemovalRegistration.ShouldNotBeNull();
            proof.Path.ShouldBe(saved.Path);
            proof.Leaf.ShouldBe(saved.Leaf);
            proof.GitDirPointer.ShouldBe(saved.GitDirPointer);
            proof.Entries.ShouldBe(saved.Entries);
        }
    }

    private sealed class LateTimerClock(TimeProvider elapsed) : TimeProvider
    {
        private readonly FakeTimeProvider _frozen = new();
        public override DateTimeOffset GetUtcNow() => elapsed.GetUtcNow();
        public override long TimestampFrequency => elapsed.TimestampFrequency;
        public override long GetTimestamp() => elapsed.GetTimestamp();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _frozen.CreateTimer(callback, state, dueTime, period);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2541_Pass_finishes_registration_before_propagating_cancellation(bool recovery, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        QuarantineSnapshot row;
        WorkspaceSlotLease b;
        string sibling, pointer;
        using (var pool = scratch.Pool(processes: scans))
        {
            if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } original)
                return;
            row = original;
            b = await pool.LeaseAsync(scratch.RequestB(), ct);
            Plant(b.Path, "marker", "live B");
            sibling = GitDir(b.Path);
            pointer = File.ReadAllText(Path.Combine(sibling, "gitdir"));
            if (recovery)
            {
                using var beforeGrant = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pool.PhaseCut = phase =>
                {
                    if (phase == "after-quarantine-worktree-unlink")
                        beforeGrant.Cancel();
                };
                try { await Should.ThrowAsync<OperationCanceledException>(() => pool.StartAsync(beforeGrant.Token)); }
                finally { pool.PhaseCut = null; }
                Path.Exists(row.Worktree).ShouldBeFalse();
                File.ReadAllText(Path.Combine(row.Registration, "gitdir")).ShouldBe(row.Pointer);
                row.AssertHeld(row.Single(pool.Ledger()), null, null, started: true);
            }

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int unlinks = 0, initial = 0, remaining = 0;
            pool.BeforeRegistrationUnlink = () =>
            {
                // The walk is serial. At the second unlink the first child has actually gone.
                if (++unlinks == 1)
                    initial = RegistrationEntries();
                else if (unlinks == 2)
                {
                    remaining = RegistrationEntries();
                    caller.Cancel();
                }
            };
            try { await Should.ThrowAsync<OperationCanceledException>(() => pool.StartAsync(caller.Token)); }
            finally { pool.BeforeRegistrationUnlink = null; }
            caller.IsCancellationRequested.ShouldBeTrue();
            ct.IsCancellationRequested.ShouldBeFalse();
            remaining.ShouldBeGreaterThan(0);
            remaining.ShouldBe(initial - 1);
            var intent = row.Single(pool.Ledger());
            row.AssertHeld(intent, null, null, started: true);
            intent.AutoRemovalRegistration.ShouldNotBeNull().GitDirPointer.ShouldBe(row.Pointer);
            Path.Exists(row.Worktree).ShouldBeFalse();
            Path.Exists(row.Registration).ShouldBeFalse();

            int RegistrationEntries() =>
                Directory.EnumerateFileSystemEntries(row.Registration, "*", SearchOption.AllDirectories).Count();
        }

        using var restarted = scratch.Pool(processes: scans);
        await restarted.StartAsync(ct);
        row.AssertClosed(restarted.Ledger(), scratch.Clock.GetUtcNow());
        AssertLeased(restarted, b);
        File.ReadAllText(Path.Combine(b.Path, "marker")).ShouldBe("live B");
        File.ReadAllText(Path.Combine(sibling, "gitdir")).ShouldBe(pointer);
    }

    private sealed class InterruptedUnlink : Exception;

    [Test]
    [Arguments("gitdir")]
    [Arguments("nested")]
    [Arguments("empty")]
    [Arguments("replacement")]
    [Arguments("parent")]
    [Arguments("extra")]
    [Arguments("changed")]
    [Arguments("gap")]
    public async Task C2541_Interrupted_registration(string scenario, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        QuarantineSnapshot row;
        WorkspaceSlotLease b;
        string sibling, pointer;
        using (RunnerWorkspaceSlotPool pool = scratch.Pool(processes: scans))
        {
            if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } original)
                return;
            row = original;
            b = await pool.LeaseAsync(scratch.RequestB(), ct);
            Plant(b.Path, "marker", "live B");
            sibling = GitDir(b.Path);
            pointer = File.ReadAllText(Path.Combine(sibling, "gitdir"));
            Plant(row.Registration, "zz-last/child");

            // Stop the nested case twice, first before any child, then inside recovery.
            await InterruptAsync(pool, scenario == "nested" ? "first" : scenario);
        }
        if (scenario == "nested")
        {
            using var recovery = scratch.Pool(processes: scans);
            await InterruptAsync(recovery, scenario);
        }

        var root = row.Registration;
        Directory.Exists(root).ShouldBeTrue();
        Path.Exists(Path.Combine(root, "gitdir")).ShouldBeFalse();
        var last = Path.Combine(root, "zz-last");
        if (scenario is "empty" or "replacement" or "parent")
            Directory.EnumerateFileSystemEntries(root).ShouldBeEmpty();
        else if (scenario == "nested")
            Directory.EnumerateFileSystemEntries(last).ShouldBeEmpty();
        else
            File.ReadAllText(Path.Combine(last, "child")).ShouldBe("x");

        // Empty replacements isolate directory identity from child comparisons.
        var aside = Path.Combine(scratch.Root, "original");
        switch (scenario)
        {
            case "replacement":
                Directory.Move(root, aside);
                Directory.CreateDirectory(root);
                break;
            case "parent":
                var parent = Path.GetDirectoryName(root)!;
                Directory.Move(parent, aside);
                Directory.CreateDirectory(parent);
                foreach (var directory in Directory.GetDirectories(aside))
                    Directory.Move(directory, Path.Combine(parent, Path.GetFileName(directory)));
                break;
            case "extra": Plant(root, "unexpected", "only copy"); break;
            case "changed": Plant(last, "child", "new bytes"); break;
            case "gap": File.Delete(Path.Combine(last, "child")); break;
        }

        var resume = scenario is "gitdir" or "nested" or "empty";
        var before = resume ? null : Tree(root);
        using var restarted = scratch.Pool(processes: scans);
        await restarted.StartAsync(ct);
        var state = restarted.Ledger();
        var now = scratch.Clock.GetUtcNow();
        if (resume)
        {
            row.AssertClosed(state, now);
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await restarted.MaintainAsync(ct);
            row.AssertClosed(restarted.Ledger(), now);
        }
        else
        {
            row.AssertHeld(row.Single(state), "automatic: registration_changed", now, started: true);
            Directory.Exists(root).ShouldBeTrue();
            Tree(root).ShouldBe(before!);
        }
        AssertLeased(restarted, b);
        File.ReadAllText(Path.Combine(b.Path, "marker")).ShouldBe("live B");
        File.ReadAllText(Path.Combine(sibling, "gitdir")).ShouldBe(pointer);

        async Task InterruptAsync(RunnerWorkspaceSlotPool owner, string cut)
        {
            var target = cut switch
            {
                "first" => null,
                "nested" => "zz-last/child",
                "empty" or "replacement" or "parent" => "zz-last",
                _ => "gitdir",
            };
            owner.BeforeRegistrationUnlink = () =>
            {
                if (target is null || !Path.Exists(Path.Combine(row.Registration, target)))
                    throw new InterruptedUnlink();
            };
            try { await Should.ThrowAsync<InterruptedUnlink>(() => owner.StartAsync(ct)); }
            finally { owner.BeforeRegistrationUnlink = null; }
            Path.Exists(row.Worktree).ShouldBeFalse();
            var intent = row.Single(owner.Ledger());
            row.AssertHeld(intent, null, null, started: true);
            intent.AutoRemovalRegistration.ShouldNotBeNull().GitDirPointer.ShouldBe(row.Pointer);
        }
    }

    [Test]
    public async Task C2541_Pass_propagates_caller_cancellation(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        if (await OpenSettledAsync(scratch, pool, scans, ct) is not { } row)
            return;

        foreach (var mode in new[] { "unrelated", "caller", "both" })
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            scans.OnScan = (_, token) =>
            {
                if (mode == "both")
                    scratch.Clock.Advance(TimeSpan.FromSeconds(20));
                if (mode != "unrelated")
                    caller.Cancel();
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException();
            };
            try { await Should.ThrowAsync<OperationCanceledException>(() => pool.StartAsync(caller.Token), mode); }
            finally { scans.OnScan = null; }
            ct.IsCancellationRequested.ShouldBeFalse();
            caller.IsCancellationRequested.ShouldBe(mode != "unrelated");
            row.AssertHeld(row.Single(pool.Ledger()), null, null);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pool.PhaseCut = phase =>
        {
            if (phase == "quarantine-removal-started")
                stop.Cancel();
        };
        try { await Should.ThrowAsync<OperationCanceledException>(() => pool.StartAsync(stop.Token)); }
        finally { pool.PhaseCut = null; }
        stop.IsCancellationRequested.ShouldBeTrue();
        ct.IsCancellationRequested.ShouldBeFalse();
        row.AssertIntact();
        var intent = row.Single(pool.Ledger());
        row.AssertHeld(intent, null, null, started: true);
        var proof = intent.AutoRemovalRegistration.ShouldNotBeNull();
        proof.Path.ShouldBe(row.Registration);
        proof.GitDirPointer.ShouldBe(row.Pointer);
        proof.Entries.ShouldNotBeEmpty();

        await pool.StartAsync(ct);
        var held = row.Single(pool.Ledger());
        row.AssertHeld(held, "automatic: worktree_reappeared", scratch.Clock.GetUtcNow(), started: true);
        held.AutoRemovalRegistration.ShouldNotBeNull().Leaf.ShouldBe(proof.Leaf);
        row.AssertIntact();
    }

    private static PhoneHomeWorkspaceSlotSettings Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var services = new ServiceCollection().Configure<PhoneHomeSettings>(configuration.GetSection("PhoneHome"))
            .BuildServiceProvider();
        return services.GetRequiredService<IOptions<PhoneHomeSettings>>().Value.WorkspaceSlots;
    }

    private static async Task QuarantineOnCleanAsync(C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, CancellationToken ct)
    {
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Faults.Add(new GitFault((cwd, args) => cwd == a.Path &&
            (args.Contains("clean") || args.Contains("status") && args.Contains("--ignored=matching")), "Permission denied"));
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        Directory.Exists(a.Path).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.Single(row => row.Path == a.Path).IsOpen.ShouldBeTrue();
    }

    private static async Task QuarantineSettledAsync(
        WorkspaceSlotLease a, RunnerWorkspaceSlotPool pool, ResetScan scans, CancellationToken ct)
    {
        scans.Arm(a.Path, false);
        (await pool.ReleaseAsync(new(a.SlotId, a.Generation, TaskA, TaskSettled: true), ct)).Outcome.ShouldBe("quarantined");
        var row = AssertReset(pool, a.Path, TaskA);
        row.SettledLeaseGeneration.ShouldBe(a.Generation);
        row.Error.ShouldContain("scan incomplete");
        scans.Clear();
    }

    private static async Task ArmLeaseResetAsync(C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool,
        ResetScan scans, WorkspaceSlotLease a, bool namedHolder)
    {
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        scans.Arm(a.Path, namedHolder);
        // Off Linux git clean runs after checkout. Detach the scratch branch after the refusal
        // so Git allows the replacement to check it out as it does after a Linux scan failure.
        if (!OperatingSystem.IsLinux())
        {
            scratch.Faults.Add(GitFault.In(a.Path, "clean", namedHolder ? "blocked by pid=4242" : "Permission denied"));
            pool.PhaseCut = phase =>
            {
                if (phase == "quarantine-recorded")
                    Git(a.Path, "checkout", "--detach");
            };
        }
    }

    private static async Task<WorkspaceSlotLease> QuarantineDuringLeaseAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, ResetScan scans, WorkspaceSlotLease a, bool namedHolder, CancellationToken ct)
    {
        await ArmLeaseResetAsync(scratch, pool, scans, a, namedHolder);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);

        var row = AssertReset(pool, a.Path, TaskB);
        row.SettledLeaseGeneration.ShouldBeNull();
        if (OperatingSystem.IsLinux())
            row.Error.ShouldContain("scan incomplete");
        row.Error.Contains("pid=", StringComparison.Ordinal).ShouldBe(namedHolder);
        b.Path.ShouldNotBe(a.Path);
        AssertLeased(pool, b);
        scans.Clear();
        return b;
    }

    private static async Task<(QuarantinedDirectoryRecord Reset, WorkspaceSlotRecord Replacement)> SettleReplacementAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, ResetScan scans, CancellationToken ct)
    {
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var originalGeneration = pool.Ledger().Slot(a.SlotId)!.DirectoryGeneration;
        var b = await QuarantineDuringLeaseAsync(scratch, pool, scans, a, false, ct);
        b.SlotId.ShouldBe(a.SlotId);
        b.Generation.ShouldBeGreaterThan(a.Generation);
        var leased = pool.Ledger();
        var replacement = leased.Slot(b.SlotId)!;
        replacement.LeaseGeneration.ShouldBe(b.Generation);
        replacement.DirectoryGeneration.ShouldBeGreaterThan(originalGeneration);
        var reset = leased.QuarantinedDirectories.ShouldHaveSingleItem();
        reset.SlotId.ShouldBe(a.SlotId);
        reset.DirectoryGeneration.ShouldBe(originalGeneration);
        reset.Outcome.ShouldBeNull();
        reset.LastAutoCheckAt.ShouldBeNull();
        if (OperatingSystem.IsLinux())
            reset.Head.ShouldBe(scratch.Base);

        // B settles the replacement before maintenance ever sees the abandoned directory.
        var release = await pool.ReleaseAsync(new(b.SlotId, b.Generation, TaskB, TaskSettled: true), ct);
        release.Outcome.ShouldBe("released");
        var row = AssertSameResetAndFreeSlot(pool.Ledger(), reset, replacement);
        row.IsOpen.ShouldBeTrue();
        row.Outcome.ShouldBeNull();
        row.LastAutoCheckAt.ShouldBeNull();
        Directory.Exists(reset.Path).ShouldBeTrue();
        return (reset, replacement);
    }

    private static QuarantinedDirectoryRecord AssertSameResetAndFreeSlot(WorkspaceSlotLedgerState state,
        QuarantinedDirectoryRecord reset, WorkspaceSlotRecord replacement)
    {
        var slot = state.Slot(replacement.Id)!;
        slot.State.ShouldBe(WorkspaceSlotStates.Free);
        slot.TaskId.ShouldBeNull();
        slot.LastTaskId.ShouldBe(TaskB);
        slot.Path.ShouldBe(replacement.Path);
        slot.LeaseGeneration.ShouldBe(replacement.LeaseGeneration);
        slot.DirectoryGeneration.ShouldBe(replacement.DirectoryGeneration);
        Directory.Exists(slot.Path).ShouldBeTrue();

        var row = state.QuarantinedDirectories.ShouldHaveSingleItem();
        row.DirId.ShouldBe(reset.DirId);
        row.Path.ShouldBe(reset.Path);
        row.SlotId.ShouldBe(reset.SlotId);
        row.DirectoryGeneration.ShouldBe(reset.DirectoryGeneration);
        row.TaskId.ShouldBe(TaskB);
        row.SettledLeaseGeneration.ShouldBeNull();
        row.Head.ShouldBe(reset.Head);
        (row.Class, row.Reason, row.Error).ShouldBe((reset.Class, reset.Reason, reset.Error));
        return row;
    }

    private static QuarantinedDirectoryRecord AssertReset(RunnerWorkspaceSlotPool pool, string path, Guid task)
    {
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        (row.Class, row.Reason).ShouldBe(("filesystem", "reset"));
        row.TaskId.ShouldBe(task);
        row.Path.ShouldBe(path);
        row.IsOpen.ShouldBeTrue();
        Directory.Exists(path).ShouldBeTrue();
        return row;
    }

    private static void AssertLeased(RunnerWorkspaceSlotPool pool, WorkspaceSlotLease lease)
    {
        var slot = pool.Ledger().Slot(lease.SlotId)!;
        slot.State.ShouldBe(WorkspaceSlotStates.Leased);
        slot.TaskId.ShouldBe(TaskB);
        slot.Path.ShouldBe(lease.Path);
        File.ReadAllText(Path.Combine(lease.Path, "b.txt")).ShouldBe("task b");
    }

    private static void AssertUnsupported(QuarantinedDirectoryRecord row)
    {
        row.IsOpen.ShouldBeTrue();
        Directory.Exists(row.Path).ShouldBeTrue();
        row.Outcome.ShouldBe("automatic: protected_removal_unsupported");
    }

    // Let the release or free-slot preflight pass. Only its subsequent reset sees the incomplete scan.
    private sealed class ResetScan : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        private string? _path;
        private int _calls;
        private bool _namedHolder;

        public void Arm(string path, bool namedHolder) => (_path, _calls, _namedHolder) = (path, 0, namedHolder);
        public void Clear() => _path = null;

        public Func<string, CancellationToken, HolderScan>? OnScan { get; set; }

        public HolderScan Scan(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return OnScan?.Invoke(path, ct) ?? Scan(path);
        }

        public HolderScan Scan(string path) => path == _path && ++_calls > 1
            ? new(false, _namedHolder ? [new WorkspaceSlotHolder(4242, "fixture", "cwd")] : [])
            : new(true, []);

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }
}

// Snapshot the original authority before the pass. Never infer the old registration from a replacement slot.
internal sealed class QuarantineSnapshot(QuarantinedDirectoryRecord original, string registration)
{
    public const string BudgetHold = "automatic: recheck_budget_exhausted";
    public string Id => original.DirId;
    public string? Head => original.Head;
    public int Generation => original.SettledLeaseGeneration!.Value;
    public string Worktree => original.Path;
    public string Registration => registration;
    public string Pointer { get; } = File.ReadAllText(Path.Combine(registration, "gitdir"));

    public static QuarantineSnapshot Capture(WorkspaceSlotLedgerState state, string path, Guid task, int generation)
    {
        var row = state.QuarantinedDirectories.Single(item => item.Path == path);
        row.TaskId.ShouldBe(task);
        row.SettledLeaseGeneration.ShouldBe(generation);
        row.LastAutoCheckAt.ShouldBeNull();
        row.Outcome.ShouldBeNull();
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeTrue();
        var replacement = state.Slot(row.SlotId).ShouldNotBeNull();
        replacement.Path.ShouldNotBe(path);
        replacement.DirectoryGeneration.ShouldBeGreaterThan(row.DirectoryGeneration);
        var snapshot = new QuarantineSnapshot(row, GitDir(path));
        snapshot.AssertHeld(row, null, null);
        return snapshot;
    }

    public QuarantinedDirectoryRecord Single(WorkspaceSlotLedgerState state)
    {
        var row = state.QuarantinedDirectories.ShouldHaveSingleItem();
        if (row.IsOpen)
            NoRelease(state);
        return row;
    }

    public static void NoRelease(WorkspaceSlotLedgerState state) =>
        state.Attention.ShouldNotContain(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased);

    private void AssertIdentity(QuarantinedDirectoryRecord row)
    {
        row.DirId.ShouldBe(Id);
        row.Path.ShouldBe(Worktree);
        row.SlotId.ShouldBe(original.SlotId);
        row.TaskId.ShouldBe(original.TaskId);
        row.DirectoryGeneration.ShouldBe(original.DirectoryGeneration);
        row.SettledLeaseGeneration.ShouldBe(original.SettledLeaseGeneration);
        row.At.ShouldBe(original.At);
        row.Head.ShouldBe(original.Head);
    }

    public void AssertHeld(QuarantinedDirectoryRecord row, string? outcome, DateTimeOffset? at, bool started = false)
    {
        AssertIdentity(row);
        row.IsOpen.ShouldBeTrue();
        row.Disposition.ShouldBeNull();
        row.ClosedAt.ShouldBeNull();
        row.Locked.ShouldBeTrue();
        row.AutoRemovalStarted.ShouldBe(started);
        row.LastAutoCheckAt.ShouldBe(at);
        row.Outcome.ShouldBe(outcome);
        if (!started)
        {
            row.AutoRemovalRegistration.ShouldBeNull();
            AssertIntact();
        }
    }

    public void AssertIntact()
    {
        File.ReadAllText(Path.Combine(Worktree, "README.md")).ShouldBe("c0824");
        File.Exists(Path.Combine(Registration, "locked")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(Registration, "gitdir")).ShouldBe(Pointer);
    }

    public void AssertClosed(WorkspaceSlotLedgerState state, DateTimeOffset at) => AssertClosed(state, Single(state), at);

    public void AssertClosed(WorkspaceSlotLedgerState state, QuarantinedDirectoryRecord row, DateTimeOffset at)
    {
        AssertIdentity(row);
        row.IsOpen.ShouldBeFalse();
        row.Disposition.ShouldBe("Pushed");
        row.ClosedAt.ShouldBe(at);
        row.Outcome.ShouldBe("removed: automatic settled-task recheck");
        Path.Exists(Worktree).ShouldBeFalse();
        Path.Exists(Registration).ShouldBeFalse();
        state.Attention.Where(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(Id);
    }
}
