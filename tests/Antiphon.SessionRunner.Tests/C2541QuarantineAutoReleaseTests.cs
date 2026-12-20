using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        var a = await QuarantineSettledAsync(scratch, pool, scans, ct);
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
        var (abandoned, b) = await QuarantineDuringLeaseAsync(scratch, pool, scans, false, ct);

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
        Directory.Exists(abandoned).ShouldBeFalse();
    }

    [Test]
    public async Task Unverified_new_lessee_reset_row_is_held(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var (abandoned, b) = await QuarantineDuringLeaseAsync(scratch, pool, scans, false, ct);
        Plant(abandoned, "late.txt", "only copy");

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertLeased(pool, b);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        Directory.Exists(abandoned).ShouldBeTrue();
        File.ReadAllText(Path.Combine(abandoned, "late.txt")).ShouldBe("only copy");
        row.AutoRemovalStarted.ShouldBeFalse();
        row.Outcome.ShouldBe(OperatingSystem.IsLinux()
            ? "automatic: dirty_or_status_unknown" : "automatic: protected_removal_unsupported");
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
        var a = await QuarantineSettledAsync(scratch, pool, scans, ct);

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
        var (abandoned, b) = await QuarantineDuringLeaseAsync(scratch, pool, scans, true, ct);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertLeased(pool, b);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        Directory.Exists(abandoned).ShouldBeTrue();
        row.Error.ShouldContain("pid=4242");
        row.LastAutoCheckAt.ShouldBeNull();
        row.Outcome.ShouldBeNull();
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

    private static async Task<WorkspaceSlotLease> QuarantineSettledAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, ResetScan scans, CancellationToken ct)
    {
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        scans.Arm(a.Path, false);
        (await pool.ReleaseAsync(new(a.SlotId, a.Generation, TaskA, TaskSettled: true), ct)).Outcome.ShouldBe("quarantined");
        var row = AssertReset(pool, a.Path, TaskA);
        row.SettledLeaseGeneration.ShouldBe(a.Generation);
        row.Error.ShouldContain("scan incomplete");
        scans.Clear();
        return a;
    }

    private static async Task<(string Abandoned, WorkspaceSlotLease Owner)> QuarantineDuringLeaseAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, ResetScan scans, bool namedHolder, CancellationToken ct)
    {
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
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

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);

        var row = AssertReset(pool, a.Path, TaskB);
        row.SettledLeaseGeneration.ShouldBeNull();
        if (OperatingSystem.IsLinux())
            row.Error.ShouldContain("scan incomplete");
        row.Error.Contains("pid=", StringComparison.Ordinal).ShouldBe(namedHolder);
        b.Path.ShouldNotBe(a.Path);
        AssertLeased(pool, b);
        scans.Clear();
        return (a.Path, b);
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

        public HolderScan Scan(string path) => path == _path && ++_calls > 1
            ? new(false, _namedHolder ? [new WorkspaceSlotHolder(4242, "fixture", "cwd")] : [])
            : new(true, []);

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }
}
