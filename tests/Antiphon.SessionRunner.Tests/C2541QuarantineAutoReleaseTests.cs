using Antiphon.Checkpoints;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using LibGit2Sharp;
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
    public async Task C2923_History_published_after_restart_releases_only_the_old_directory(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        var originalRefs = ScratchGit.RefListing(scratch.Origin);
        WorkspaceSlotLease lease, successor;
        string commit;
        using (var pool = scratch.Pool())
        {
            (lease, commit) = await QuarantineHistoryAsync(scratch, pool, true, ct);
            successor = await pool.LeaseAsync(scratch.RequestB(), ct);
            successor.SlotId.ShouldBe(lease.SlotId);
            successor.Path.ShouldNotBe(lease.Path);
        }
        var registration = GitDir(lease.Path);
        var before = Tree(successor.Path);
        using var restarted = scratch.Pool();
        await restarted.StartAsync(ct);
        var held = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.IsOpen.ShouldBeTrue();
        held.AutoRemovalStarted.ShouldBeFalse();
        File.ReadAllText(Path.Combine(registration, "logs", "HEAD")).ShouldContain(commit);
        ScratchGit.RefListing(scratch.Origin).ShouldBe(originalRefs);
        if (!OperatingSystem.IsLinux())
        {
            held.SettledLeaseGeneration.ShouldBeNull();
            held.LastAutoCheckAt.ShouldBeNull();
            return;
        }

        // Only the fixture publishes, on another branch and without updating the runner's tracking refs.
        PublishHistory(scratch, commit);
        Plant(lease.Path, Report, "after restart");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await restarted.MaintainAsync(ct);
        AssertClosedOnce(restarted, held.DirId);
        held.SettledLeaseGeneration.ShouldBe(lease.Generation);
        held.Outcome.ShouldBe("automatic: unpushed_or_history_unknown");
        Directory.Exists(lease.Path).ShouldBeFalse();
        Directory.Exists(registration).ShouldBeFalse();
        var retained = Path.Combine(restarted.RetainedRoot, TaskA.ToString("N"), lease.Generation.ToString(), Report);
        File.ReadAllText(retained).ShouldBe("after restart");

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await restarted.MaintainAsync(ct);
        AssertClosedOnce(restarted, held.DirId);
        AssertLeased(restarted, successor);
        restarted.Ledger().Slot(successor.SlotId)!.LeaseGeneration.ShouldBe(successor.Generation);
        Tree(successor.Path).ShouldBe(before);
        LogGitStarts(scratch);
    }

    [Test]
    [Arguments("unsettled", null)]
    [Arguments("legacy", null)]
    [Arguments("stale", "automatic: identity")]
    [Arguments("dirty", "automatic: dirty_or_status_unknown")]
    [Arguments("occupied", "automatic: workspace_in_use_or_unknown")]
    [Arguments("holder", "automatic: holders")]
    public async Task C2923_History_publication_alone_cannot_release(string reason, string? outcome, CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        using var pool = scratch.Pool(service: service);
        var (lease, commit) = await QuarantineHistoryAsync(scratch, pool, reason != "unsettled", ct);
        PublishHistory(scratch, commit);
        if (reason is "legacy" or "stale")
        {
            using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
            var state = ledger.Read();
            state.QuarantinedDirectories.Single().SettledLeaseGeneration = reason == "legacy" ? null : lease.Generation + 1;
            ledger.Write(state);
        }
        if (reason == "dirty")
            Plant(lease.Path, "private.txt", "only copy");
        if (reason == "occupied")
        {
            var gate = new RunnerWorkspaceUseGate(new(scratch.Root + "/journal", Guid.NewGuid().ToString()));
            service.WorkspaceUseGate = gate;
            gate.CompleteCensus();
            gate.RecordOwner(lease.Path, Guid.NewGuid(), () => true);
        }
        if (reason == "holder")
            scratch.Processes.Holders = _ => [new WorkspaceSlotHolder(7, "fixture", "cwd")];

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var stateAfter = pool.Ledger();
        var row = stateAfter.QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        row.AutoRemovalStarted.ShouldBeFalse();
        row.Outcome.ShouldBe(OperatingSystem.IsLinux() ? outcome : null);
        if (outcome is null)
        {
            row.SettledLeaseGeneration.ShouldBeNull();
            row.LastAutoCheckAt.ShouldBeNull();
        }
        stateAfter.Attention.ShouldNotContain(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased);
        File.Exists(Path.Combine(GitDir(lease.Path), "locked")).ShouldBeTrue();
        if (reason == "dirty")
            File.ReadAllText(Path.Combine(lease.Path, "private.txt")).ShouldBe("only copy");
    }

    [Test]
    public async Task C2923_History_rotates_three_of_four_checks_per_active_interval(CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        using var pool = scratch.Pool(Settings(s => s.AutoReleaseVerifiedQuarantines = false), service: service);
        var executor = new RunnerWorkspaceSlotExecutor(() => service, "runner-a", null, scratch.Clock);
        using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
        var state = ledger.Read();
        // Four history rows are older than all four lingering rows. A skipped row must cost no slot.
        foreach (var id in new[] { "one", "two", "three", "four", "a", "b", "c", "d" })
            state.QuarantinedDirectories.Add(new()
            {
                DirId = id, Path = scratch.Slot(id), TaskId = TaskA, Branch = BranchA, Head = scratch.ShaA,
                Class = "custody", Reason = id.Length > 1 ? "unpushed" : "lingering", Locked = true,
                SettledLeaseGeneration = 1, At = T0.AddMinutes(state.QuarantinedDirectories.Count - 8),
            });
        ledger.Write(state);

        string[] CheckedNow() => pool.Ledger().QuarantinedDirectories
            .Where(row => row.LastAutoCheckAt == scratch.Clock.GetUtcNow()).Select(row => row.DirId).ToArray();
        await executor.MaintainAsync(ct);
        if (!OperatingSystem.IsLinux())
        {
            CheckedNow().ShouldBe(new[] { "a", "b", "c", "d" });
            return;
        }
        CheckedNow().ShouldBe(new[] { "one", "two", "three", "a" });
        scratch.Clock.Advance(TimeSpan.FromMinutes(14));
        await executor.MaintainAsync(ct);
        CheckedNow().ShouldBeEmpty();
        scratch.Clock.Advance(TimeSpan.FromMinutes(1));
        await executor.MaintainAsync(ct);
        CheckedNow().ShouldBe(new[] { "four", "b", "c", "d" });
    }

    [Test]
    public void C2923_History_incomplete_records_are_never_candidates()
    {
        var row = new QuarantinedDirectoryRecord { Class = "custody", Reason = "unpushed", Locked = true,
            TaskId = TaskA, Branch = BranchA, Head = new string('a', 40), SettledLeaseGeneration = 0 };
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeFalse();
        row.SettledLeaseGeneration = 1;
        row.Locked = false;
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeFalse();
        row.Locked = true;
        row.TaskId = null;
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeFalse();
        row.TaskId = TaskA;
        row.Branch = "";
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeFalse();
        row.Branch = BranchA;
        row.Head = null;
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeFalse();
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(29, 10)]
    public async Task C2923_Lock_published_build_leaves_on_its_turn(int older, int passes, CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        using var pool = scratch.Pool(service: service);
        var executor = new RunnerWorkspaceSlotExecutor(() => service, "runner-a", null, scratch.Clock);
        await executor.MaintainAsync(ct);
        var (lease, commit) = await QuarantineHistoryAsync(scratch, pool, true, ct, build: true);
        var registration = GitDir(lease.Path);
        new FileInfo(Path.Combine(registration, WorktreeOutputLock.FileName)).Length.ShouldBe(0);
        var successor = await pool.LeaseAsync(scratch.RequestB(), ct);
        var before = Tree(successor.Path);
        PublishHistory(scratch, commit);
        using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
        var state = ledger.Read();
        var id = state.QuarantinedDirectories.Single().DirId;
        // Older rows fail ownership cheaply. Only the last row needs real Git and a build tree.
        for (var i = 0; i < older; i++)
            state.QuarantinedDirectories.Add(new()
            {
                DirId = $"older-{i}", Path = scratch.Slot($"missing-{i}"), TaskId = TaskA, Branch = BranchA,
                Head = scratch.ShaA, Class = "custody", Reason = "unpushed", Locked = true,
                SettledLeaseGeneration = 1, At = T0.AddMinutes(i - older),
            });
        ledger.Write(state);
        for (var pass = 1; pass <= passes; pass++)
        {
            File.Exists(Path.Combine(lease.Path, "bin", "output.dll")).ShouldBeTrue();
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await executor.MaintainAsync(ct);
        }
        var row = pool.Ledger().QuarantinedDirectories.Single(item => item.DirId == id);
        if (!OperatingSystem.IsLinux())
        {
            row.LastAutoCheckAt.ShouldBeNull();
            row.IsOpen.ShouldBeTrue();
            return;
        }
        row.ClosedAt.ShouldBe(scratch.Clock.GetUtcNow(), row.Outcome);
        row.Disposition.ShouldBe("Pushed");
        Directory.Exists(lease.Path).ShouldBeFalse();
        Directory.Exists(registration).ShouldBeFalse();
        AssertLeased(pool, successor);
        Tree(successor.Path).ShouldBe(before);
        pool.Ledger().Attention.Where(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(id);
    }

    [Test]
    [Arguments("shared")]
    [Arguments("exclusive")]
    [Arguments("symlink")]
    [Arguments("hardlink")]
    [Arguments("bytes")]
    [Arguments("directory")]
    [Arguments("nested")]
    [Arguments("holder")]
    [Arguments("other")]
    [Arguments("modules")]
    public async Task C2923_Lock_protected_registration_stays_intact(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }
        var registration = GitDir(lease.Path);
        var file = Path.Combine(registration, WorktreeOutputLock.FileName);
        var outside = Path.Combine(scratch.Root, "outside");
        File.WriteAllText(outside, "");
        if (shape == "symlink") File.CreateSymbolicLink(file, outside);
        else if (shape == "hardlink") Antiphon.Tests.TestHelpers.NativeHardLink.Create(file, outside);
        else if (shape == "directory") Directory.CreateDirectory(file);
        else File.WriteAllText(file, shape == "bytes" ? "keep" : "");
        if (shape == "nested") Plant(registration, "sub/" + WorktreeOutputLock.FileName, "");
        if (shape == "holder") Plant(registration, $"antiphon-build-output.{Guid.NewGuid():N}.holder", "");
        if (shape == "other") Plant(registration, "other.lock", "");
        if (shape == "modules") Directory.CreateDirectory(Path.Combine(registration, "modules"));

        // No token alongside these two locks. The descriptor alone must suffice.
        using var held = shape switch
        {
            "shared" => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read),
            "exclusive" => File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None),
            _ => null,
        };
        await pool.MaintainAsync(ct);
        var row = pool.Ledger().QuarantinedDirectories.Single();
        row.IsOpen.ShouldBeTrue();
        row.AutoRemovalStarted.ShouldBeFalse();
        if (shape != "symlink")
            row.Outcome.ShouldBe("automatic: registration_busy_or_protected");
        Path.Exists(file).ShouldBeTrue();
        File.Exists(Path.Combine(lease.Path, "a.txt")).ShouldBeTrue();
        if (shape == "bytes") File.ReadAllText(file).ShouldBe("keep");
        if (shape == "symlink") new FileInfo(file).LinkTarget.ShouldBe(outside);
    }

    [Test]
    [Arguments("after-quarantine-intent")]
    [Arguments("after-quarantine-worktree-unlink")]
    [Arguments("during-quarantine-registration-removal")]
    public async Task C2923_Lock_removal_holds_exclusively_and_reacquires_on_restart(string cut, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }
        var registration = GitDir(lease.Path);
        var file = Path.Combine(registration, WorktreeOutputLock.FileName);
        File.WriteAllText(file, "");
        void AssertExclusive()
        {
            File.Exists(file).ShouldBeTrue();
            Should.Throw<IOException>(() => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose());
        }
        pool.PhaseCut = phase =>
        {
            if (phase != cut) return;
            AssertExclusive();
            throw new InvalidOperationException(phase);
        };
        (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct))).Message.ShouldBe(cut);
        var intent = pool.Ledger().QuarantinedDirectories.Single();
        intent.AutoRemovalRegistration.ShouldNotBeNull().Entries.ShouldContain(e => e.Path == WorktreeOutputLock.FileName);
        using var restarted = scratch.Pool();
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await restarted.StartAsync(ct);
            var held = restarted.Ledger().QuarantinedDirectories.Single();
            held.IsOpen.ShouldBeTrue();
            held.Outcome.ShouldBe("automatic: registration_busy_or_protected");
            File.Exists(file).ShouldBeTrue();
            Directory.Exists(lease.Path).ShouldBe(cut == "after-quarantine-intent");
        }
        var checkedRemoval = false;
        restarted.PhaseCut = phase =>
        {
            if (phase != "during-quarantine-registration-removal") return;
            AssertExclusive();
            checkedRemoval = true;
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await restarted.MaintainAsync(ct);
        checkedRemoval.ShouldBeTrue();
        Directory.Exists(registration).ShouldBeFalse();
        Directory.Exists(lease.Path).ShouldBeFalse();
        await restarted.MaintainAsync(ct);
        AssertClosedOnce(restarted, intent.DirId);
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2923_Trim_private_history_keeps_everything_except_proved_output(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        using var pool = scratch.Pool();
        var (lease, commit) = await QuarantineHistoryAsync(scratch, pool, true, ct, build: true);
        var successor = await pool.LeaseAsync(scratch.RequestB(), ct);
        var before = Tree(successor.Path);
        var path = lease.Path;
        var registration = GitDir(path);
        Plant(path, "a.txt", "stash this");
        Git(path, "stash", "push", "--", "a.txt");
        Plant(path, "a.txt", "working change");
        Plant(path, "private.txt", "only copy");
        Plant(path, "src/Q/bin", "tracked file");
        Plant(path, "src/Q/obj/staged", "tracked inside output");
        Git(path, "add", "-f", "--", "src/Q/bin", "src/Q/obj/staged");
        Plant(path, "src/Q/obj/ignored");
        foreach (var evidence in new[] { Report, "TestResults/r.trx", "session.log", "logs/status", "scratch/bin/notes",
                     "src/P/bin-old/data", "client/dist/bin/asset", "src/P/node_modules/lib", ".antiphon/src/P/bin/note" })
            Plant(path, evidence);
        var kept = Tree(path);
        var refs = ScratchGit.RefListing(scratch.Clone);
        var log = File.ReadAllText(Path.Combine(registration, "logs", "HEAD"));
        log.ShouldContain(commit);
        var index = Git(path, "ls-files", "--stage");
        Plant(path, "src/P/bin/Debug/result.dll", "build");
        Plant(path, "src/P/obj/assets", "obj");
        scratch.Clock.Advance(TimeSpan.FromHours(1));
        await pool.MaintainAsync(ct);
        Directory.Exists(path + "/src/P/bin").ShouldBeTrue();

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        Directory.Exists(path + "/src/P/bin").ShouldBeFalse();
        Directory.Exists(path + "/src/P/obj").ShouldBeFalse();
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        row.AutoRemovalStarted.ShouldBeFalse();
        row.Outcome.ShouldBe("automatic: unpushed_or_history_unknown");
        TrimmedBytes(pool).ShouldBe(8);
        row.Bytes.ShouldBe(scratch.Disk.Physical.Measure(path, new(scratch.Clock, TimeSpan.FromSeconds(8), ct)).Bytes!.Value);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        TrimmedBytes(pool).ShouldBe(8);
        pool.Ledger().QuarantinedDirectories.Single().Bytes.ShouldBe(row.Bytes);
        Tree(path).ShouldBe(kept);
        Git(path, "ls-files", "--stage").ShouldBe(index);
        ScratchGit.RefListing(scratch.Clone).ShouldBe(refs);
        File.ReadAllText(Path.Combine(registration, "logs", "HEAD")).ShouldBe(log);
        Git(path, "cat-file", "-t", commit).Trim().ShouldBe("commit");
        File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
        AssertLeased(pool, successor);
        Tree(successor.Path).ShouldBe(before);
    }

    [Test]
    [Arguments("link")]
    [Arguments("hardlink")]
    [Arguments("node_modules")]
    [Arguments(".antiphon")]
    [Arguments("TestResults")]
    [Arguments("logs")]
    [Arguments("test.trx")]
    [Arguments("test.log")]
    [Arguments("test.log.1")]
    [Arguments("build.binlog")]
    [Arguments(".git")]
    [Arguments("not-ignored")]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2923_Trim_refuses_the_whole_protected_root(string kind, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        using var pool = scratch.Pool();
        var (lease, _) = await QuarantineHistoryAsync(scratch, pool, true, ct);
        var path = lease.Path;
        var outside = scratch.Root + "/outside";
        File.WriteAllText(outside, "private");
        Plant(path, "src/P/obj/also-keep");
        if (kind == "link") File.CreateSymbolicLink(path + "/src/P/obj/link", outside);
        else if (kind == "hardlink") Antiphon.Tests.TestHelpers.NativeHardLink.Create(path + "/src/P/obj/link", outside);
        else if (kind == "not-ignored") File.AppendAllText(path + "/.gitignore", "!src/P/obj/\n");
        else Plant(path, "src/P/obj/" + kind + (kind is "test.trx" or "test.log" or "test.log.1" or "build.binlog" ? "" : "/private"));
        var kept = Tree(path);
        Plant(path, "src/Q/bin/out", "build");
        scratch.Clock.Advance(TimeSpan.FromMinutes(61));
        await pool.MaintainAsync(ct);
        Directory.Exists(path + "/src/Q/bin").ShouldBeFalse();
        Tree(path).ShouldBe(kept);
        File.ReadAllText(outside).ShouldBe("private");
        TrimmedBytes(pool).ShouldBe(5);
    }

    [Test]
    [Arguments("blocked-or-parked")]
    [Arguments("holder")]
    [Arguments("build")]
    [Arguments("token")]
    [Arguments("disabled")]
    [Arguments("fence")]
    [Arguments("legacy")]
    [Arguments("stale")]
    [NativeLinuxOnly("CARD-2943: only sees that output is not trimmed, and Windows never trims")]
    public async Task C2923_Trim_requires_settled_owner_and_exclusive_use(string reason, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        var fence = scratch.Root + "/fence";
        using var pool = scratch.Pool(Settings(s => s.RcFencePath = fence));
        // Blocked owners, including parked ones, never grant TaskSettled, even with no holder.
        var (lease, _) = await QuarantineHistoryAsync(scratch, pool, reason != "blocked-or-parked", ct, build: true);
        Plant(lease.Path, "src/P/bin/out");
        if (reason == "holder") scratch.Processes.Holders = _ => [new WorkspaceSlotHolder(7, "fixture", "cwd")];
        if (reason == "token") Plant(GitDir(lease.Path), "antiphon-build-output.test.holder");
        if (reason == "disabled") pool.Settings.AutoReleaseVerifiedQuarantines = false;
        if (reason == "fence") File.WriteAllText(fence, "held");
        if (reason is "legacy" or "stale")
        {
            using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
            var state = ledger.Read();
            state.QuarantinedDirectories.Single().SettledLeaseGeneration = reason == "legacy" ? null : lease.Generation + 1;
            ledger.Write(state);
        }
        using var held = reason == "build"
            ? File.Open(Path.Combine(GitDir(lease.Path), WorktreeOutputLock.FileName), FileMode.Open, FileAccess.Read, FileShare.Read)
            : null;
        scratch.Clock.Advance(TimeSpan.FromHours(2));
        await pool.MaintainAsync(ct);
        File.ReadAllText(lease.Path + "/src/P/bin/out").ShouldBe("x");
        pool.Ledger().QuarantinedDirectories.Single().IsOpen.ShouldBeTrue();
        TrimmedBytes(pool).ShouldBeNull();
    }

    [Test]
    [Arguments("during")]
    [Arguments("before-quarantine-trim-receipt")]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2923_Trim_restart_reproves_and_counts_once(string cut, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        using var pool = scratch.Pool();
        var (lease, _) = await QuarantineHistoryAsync(scratch, pool, true, ct, build: true);
        Plant(lease.Path, "src/P/bin/a", "aa");
        Plant(lease.Path, "src/P/bin/b", "bb");
        Plant(lease.Path, Report, "evidence");
        var file = Path.Combine(GitDir(lease.Path), WorktreeOutputLock.FileName);
        var files = 0;
        pool.BeforeTrimEntry = name =>
        {
            if (cut != "during" || !File.Exists(name) || ++files != 2) return;
            Should.Throw<IOException>(() => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose());
            throw new InvalidOperationException(cut);
        };
        pool.PhaseCut = phase => { if (phase == cut) throw new InvalidOperationException(cut); };
        scratch.Clock.Advance(TimeSpan.FromHours(2));
        (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct))).Message.ShouldBe(cut);
        TrimmedBytes(pool).ShouldBeNull();
        using var restarted = scratch.Pool();
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await restarted.StartAsync(ct);
            TrimmedBytes(restarted).ShouldBeNull();
            if (cut == "during") Directory.GetFiles(lease.Path + "/src/P/bin").Length.ShouldBe(1);
        }
        for (var i = 0; i < 2; i++)
        {
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            await restarted.MaintainAsync(ct);
            Directory.Exists(lease.Path + "/src/P/bin").ShouldBeFalse();
            TrimmedBytes(restarted).ShouldBe(4);
            File.ReadAllText(Path.Combine(lease.Path, Report)).ShouldBe("evidence");
            restarted.Ledger().QuarantinedDirectories.Single().IsOpen.ShouldBeTrue();
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2923_Trim_settled_dirty_folder_never_grants_whole_tree_release(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "only-copy");
        Plant(lease.Path, "src/P/bin/out");
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA, TaskSettled: true), ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Clock.Advance(TimeSpan.FromHours(2));
        await pool.MaintainAsync(ct);
        var row = pool.Ledger().QuarantinedDirectories.Single();
        row.Reason.ShouldBe("dirty");
        row.IsOpen.ShouldBeTrue();
        RunnerWorkspaceSlotPool.IsAutoRecheckable(row).ShouldBeFalse();
        File.ReadAllText(lease.Path + "/only-copy").ShouldBe("x");
        Directory.Exists(lease.Path + "/src/P/bin").ShouldBeFalse();
        TrimmedBytes(pool).ShouldBe(1);
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2923_Trim_roots_share_the_metadata_inventory_budget(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        using var pool = scratch.Pool();
        var (lease, _) = await QuarantineHistoryAsync(scratch, pool, true, ct);
        foreach (var name in new[] { "bin", "obj" })
        {
            var root = Directory.CreateDirectory(lease.Path + "/src/P/" + name);
            using var file = File.Create(Path.Combine(root.FullName, "sparse"));
            file.SetLength(11 * FakeDisk.GiB);
        }
        scratch.Clock.Advance(TimeSpan.FromHours(2));
        await pool.MaintainAsync(ct);
        TrimmedBytes(pool).ShouldBeNull();
        pool.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("automatic: unproven_content");
        File.Exists(lease.Path + "/src/P/bin/sparse").ShouldBeTrue();
        File.Exists(lease.Path + "/src/P/obj/sparse").ShouldBeTrue();
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not trim build output or retire an idle slot yet")]
    public async Task C2923_Trim_published_reset_held_by_a_debug_pipe(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.Disk.Physical = new();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        var fifo = Path.Combine(lease.Path, ".antiphon", "clr-debug-pipe");
        Directory.CreateDirectory(Path.GetDirectoryName(fifo)!);
        using (var mkfifo = System.Diagnostics.Process.Start(
                   new System.Diagnostics.ProcessStartInfo("mkfifo", [fifo]) { UseShellExecute = false })!)
        {
            await mkfifo.WaitForExitAsync(ct);
            mkfifo.ExitCode.ShouldBe(0);
        }
        Plant(lease.Path, "src/Q/bin/out");
        scratch.Clock.Advance(TimeSpan.FromHours(2));
        await pool.MaintainAsync(ct);
        var row = pool.Ledger().QuarantinedDirectories.Single();
        row.IsOpen.ShouldBeTrue();
        row.AutoRemovalStarted.ShouldBeFalse();
        row.Outcome.ShouldBe("automatic: unproven_content");
        Path.Exists(fifo).ShouldBeTrue();
        Directory.Exists(lease.Path + "/src/Q/bin").ShouldBeFalse();
        TrimmedBytes(pool).ShouldBe(1);
    }

    private static long? TrimmedBytes(RunnerWorkspaceSlotPool pool)
    {
        using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ledger.LedgerPath));
        return json.RootElement.GetProperty("quarantinedDirectories")[0].TryGetProperty("trimmedOutputBytes", out var value)
            ? value.GetInt64() : null;
    }

    private static async Task<(WorkspaceSlotLease Lease, string Commit)> QuarantineHistoryAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, bool settled, CancellationToken ct, bool build = false)
    {
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        if (build)
        {
            using var output = await WorktreeOutputLock.AcquireAsync(lease.Path, true, TimeSpan.Zero, _ => null, _ => { }, ct);
            output.ShouldNotBeNull().FilePath.ShouldBe(Path.Combine(GitDir(lease.Path), WorktreeOutputLock.FileName));
            Plant(lease.Path, "bin/output.dll", "build");
        }
        var commit = ScratchGit.CommitOnTreeOf(lease.Path, scratch.ShaA, "reflog only", "c2923");
        File.AppendAllText(Path.Combine(GitDir(lease.Path), "logs", "HEAD"),
            commit + " " + scratch.ShaA + " c2923 <c2923@localhost> 1700000000 +0000\treset\n");
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA, TaskSettled: settled), ct))
            .Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        (entry.Class, entry.Reason).ShouldBe(("custody", "unpushed"));
        entry.Error.ShouldContain(commit);
        entry.Head.ShouldBe(scratch.ShaA);
        entry.Branch.ShouldBe(BranchA);
        entry.Locked.ShouldBeTrue();
        return (lease, commit);
    }

    private static void PublishHistory(C0824SlotScratch scratch, string commit)
    {
        const string published = "refs/heads/published-side";
        Git(scratch.Origin, "fetch", scratch.Clone, commit + ":" + published);
        ScratchGit.RefSha(scratch.Origin, published).ShouldBe(commit);
    }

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
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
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

        if (!settled && !OperatingSystem.IsLinux())
        {
            // CARD-2943: the release itself sets the slot aside there, so no lease ever meets it.
            (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
            File.ReadAllText(Path.Combine(nested, "README.md")).ShouldBe("only copy");
            return;
        }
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

    // CARD-2688. A row naming a live holder is never rechecked. Once every named holder is gone the normal
    // automatic release rechecks it with all its checks. complete=true is the ws-16-d14 shape
    // (`lingering: pid=2554 argv0=find`); off Linux no holder is proven gone.
    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task Unsettled_reset_row_naming_a_pid_is_rechecked_only_once_it_is_gone(bool alive, bool complete,
        CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan
        {
            HolderPid = alive ? Environment.ProcessId : OperatingSystem.IsLinux() ? ExitedPid() : 4242,
            Complete = complete,
        };
        using var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await QuarantineDuringLeaseAsync(scratch, pool, scans, a, true, ct);
        if (OperatingSystem.IsLinux())
            pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Error.ShouldContain("pid=" + scans.HolderPid);
        // The removal deletes both names of an inode it inventoried itself (the esbuild pair of ws-16-d14).
        const string first = "client/node_modules/@esbuild/linux-x64/bin/esbuild";
        Plant(a.Path, first);
        Directory.CreateDirectory(a.Path + "/client/node_modules/esbuild/bin");
        Antiphon.Tests.TestHelpers.NativeHardLink.Create(a.Path + "/client/node_modules/esbuild/bin/esbuild", a.Path + "/" + first);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        AssertLeased(pool, b);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        if (alive || !OperatingSystem.IsLinux())
        {
            row.IsOpen.ShouldBeTrue();
            Directory.Exists(a.Path).ShouldBeTrue();
            row.Error.ShouldContain("pid=");
            row.LastAutoCheckAt.ShouldBeNull();
            row.Outcome.ShouldBeNull();
            return;
        }
        row.Outcome.ShouldBe("removed: automatic settled-task recheck");
        row.Disposition.ShouldBe("Pushed");
        row.IsOpen.ShouldBeFalse();
        Directory.Exists(a.Path).ShouldBeFalse();
    }

    // CARD-2688. A holder is the pid and its start time. A reused pid is another process; a legacy row that
    // names a live pid without a start is not proven gone; one live holder keeps the row.
    [Test]
    public void C2688_Named_holder_identity_is_pid_and_start_time()
    {
        var self = Environment.ProcessId;
        var start = ProcWorkspaceSlotProcessProbe.StartTime(self);
        var dead = OperatingSystem.IsLinux() ? ExitedPid() : 4242;
        bool Gone(string error) => ProcWorkspaceSlotProcessProbe.NamedProcessesGone(error);

        Gone("lingering: scan incomplete").ShouldBeFalse();
        Gone("lingering: pid=" + self + " argv0=x kind=cwd").ShouldBeFalse();
        if (!OperatingSystem.IsLinux())
        {
            start.ShouldBe("");
            Gone("lingering: pid=" + dead + " argv0=find kind=cwd").ShouldBeFalse();
            return;
        }
        start.ShouldNotBeNullOrEmpty();
        ProcWorkspaceSlotProcessProbe.StartTime(dead).ShouldBeNull();
        Gone("lingering: pid=" + self + " start=" + start + " argv0=x kind=cwd").ShouldBeFalse();
        Gone("lingering: pid=" + self + " start=" + start + "0 argv0=x kind=cwd").ShouldBeTrue();
        Gone("lingering: pid=" + dead + " argv0=find kind=cwd").ShouldBeTrue();
        Gone("clean: lingering: pid=" + dead + " argv0=find kind=cwd; pid=" + self + " start=" + start + " argv0=x kind=fd").ShouldBeFalse();
        Gone("lingering: ppid=" + dead + " argv0=find").ShouldBeFalse();
    }

    private static int ExitedPid()
    {
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("true") { UseShellExecute = false })!;
        child.WaitForExit();
        return child.Id;
    }

    private static PhoneHomeWorkspaceSlotSettings Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var services = new ServiceCollection().Configure<PhoneHomeSettings>(configuration.GetSection("PhoneHome"))
            .BuildServiceProvider();
        return services.GetRequiredService<IOptions<PhoneHomeSettings>>().Value.WorkspaceSlots;
    }

    [Test]
    [Arguments("restart")]
    [Arguments("renumbered device")]
    [Arguments("Pushed")]
    [Arguments("replacement")]
    [Arguments("reflog")]
    [Arguments("gitdir")]
    [Arguments("commondir")]
    [Arguments("HEAD")]
    public async Task C2803_Recover_registration_on_remounted_volume(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        var registration = GitDir(lease.Path);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }
        var pointer = shape is "gitdir" or "commondir" or "HEAD" ? Path.Combine(registration, shape) : null;
        // A malformed common directory breaks Git's origin refresh before the proof is read.
        // Use real repositories at equal-length paths so Git can still inspect the registration.
        if (shape == "commondir")
            File.WriteAllText(pointer!, scratch.Clone + "/./.git\n");
        if (pointer is not null)
            File.SetLastWriteTimeUtc(pointer, OldMtime);
        pool.PhaseCut = phase =>
        {
            if (phase == "after-quarantine-worktree-unlink")
                throw new InvalidOperationException(phase);
        };
        (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct)))
            .Message.ShouldBe("after-quarantine-worktree-unlink");
        Directory.Exists(lease.Path).ShouldBeFalse();

        // Give the scratch ledger the volume numbers from another mount namespace.
        using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
        var state = ledger.Read();
        var row = state.QuarantinedDirectories.Single();
        var proof = row.AutoRemovalRegistration.ShouldNotBeNull();
        proof.WorktreeRemoved.ShouldBe(true);
        string PriorDevice(string identity) => shape == "renumbered device" ? "bad" + identity[identity.IndexOf(':')..] : identity;
        row.AutoRemovalRegistration = proof with
        {
            Leaf = proof.Leaf with
            {
                Mount = proof.Leaf.Mount + 1, ParentIdentity = PriorDevice(proof.Leaf.ParentIdentity),
                Identity = PriorDevice(proof.Leaf.Identity),
            },
            Entries = proof.Entries.Select(e => e with { Identity = PriorDevice(e.Identity!) }).ToArray(),
        };
        ledger.Write(state);
        // Like chown, a chmod to the existing mode advances ctime alone.
        foreach (var path in Directory.EnumerateFileSystemEntries(registration, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(path, File.GetUnixFileMode(path));
        RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(registration + "/HEAD").WriteStamp
            .ShouldNotBe(proof.Entries.Single(e => e.Path == "HEAD").WriteStamp);

        var refusal = "registration_changed";
        if (pointer is not null)
        {
            // Same inode, length and full mtime. Only the contents distinguish this change.
            var original = File.ReadAllText(pointer);
            var changed = shape == "commondir" ? scratch.Origin + "/.git\n" : "x" + original[1..];
            changed.Length.ShouldBe(original.Length);
            File.WriteAllText(pointer, changed);
            File.SetLastWriteTimeUtc(pointer, OldMtime);
        }
        if (shape == "replacement")
        {
            var old = registration + "-original";
            Directory.Move(registration, old);
            Directory.CreateDirectory(registration);
            foreach (var path in Directory.GetFileSystemEntries(old))
                Directory.Move(path, Path.Combine(registration, Path.GetFileName(path)));
        }
        if (shape == "reflog")
        {
            var commit = ScratchGit.CommitOnTreeOf(scratch.Clone, scratch.ShaA, "private", "c2803");
            File.AppendAllText(registration + "/logs/HEAD",
                commit + " " + scratch.ShaA + " c2803 <c2803@localhost> 1700000000 +0000\treset\n");
            refusal = "commit " + commit + " is not on origin";
        }

        using var restarted = scratch.Pool();
        if (shape == "Pushed")
        {
            var result = await restarted.ReleaseQuarantineAsync(new(row.DirId, "Pushed", "verified"), ct);
            result.Outcome.ShouldBe("removed");
            ledger.Read().QuarantinedDirectories.Single().Outcome.ShouldBe("removed: verified");
        }
        else
        {
            await restarted.StartAsync(ct);
            if (pointer is not null || shape is "replacement" or "reflog")
            {
                var held = restarted.Ledger().QuarantinedDirectories.Single();
                held.IsOpen.ShouldBeTrue();
                held.Outcome.ShouldBe("automatic: " + refusal);
                var retry = await restarted.ReleaseQuarantineAsync(new(row.DirId, "Pushed", "verified"), ct);
                LogGitStarts(scratch);
                retry.Outcome.ShouldBe("refused");
                retry.Detail.ShouldBe(refusal);
                File.Exists(registration + "/locked").ShouldBeTrue();
                return;
            }
            AssertClosedOnce(restarted, row.DirId);
        }
        LogGitStarts(scratch);
        Directory.Exists(registration).ShouldBeFalse();
    }

    private static void LogGitStarts(C0824SlotScratch scratch) =>
        Console.WriteLine("C2803 Git starts including helpers=" +
            File.ReadLines(scratch.GitTrace!).Count(line => line.Contains("\"event\":\"version\"")));

    [Test]
    [Arguments(17, false)]
    [Arguments(128, false)]
    [Arguments(100, true)]
    [Arguments(129, false)]
    public async Task C2803_Nested_repositories_keep_their_own_custody(int count, bool unpublished, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }
        var root = Path.Combine(lease.Path, "nested");
        var worktree = Path.Combine(root, "0");
        Repository.Init(worktree);
        if (unpublished)
        {
            Plant(worktree, "private", "only copy");
            ScratchGit.CommitPath(worktree, "private", "private", "c2803");
        }
        for (var i = 1; i < count; i++)
            Repository.Init(Path.Combine(root, i.ToString()), isBare: true);
        await pool.MaintainAsync(ct);
        LogGitStarts(scratch);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        if (unpublished || count > 128)
        {
            row.IsOpen.ShouldBeTrue();
            row.Outcome.ShouldBe(unpublished ? "automatic: nested_unpushed" : "automatic: nested_limit");
            if (unpublished)
                File.ReadAllText(Path.Combine(worktree, "private")).ShouldBe("only copy");
            Directory.GetDirectories(root).Length.ShouldBe(count);
            return;
        }
        AssertClosedOnce(pool, row.DirId);
        Directory.Exists(lease.Path).ShouldBeFalse();
        scratch.Argv.Where(args => args.Contains("rev-list") && args.Contains("--git-dir"))
            .Select(args => args[Array.IndexOf(args, "--git-dir") + 1]).Distinct().Count().ShouldBe(count);
    }

    // CARD-2803. ws-06 is a settled detach; ws-26 is a cold-reset row with an empty reflog.
    // CARD-2908. Exercise both old proofs and the crash between unlink and its receipt.
    [Test]
    [Arguments("ws06-auto")]
    [Arguments("ws06-pushed")]
    [Arguments("ws26-auto")]
    [Arguments("ws26-pushed")]
    [Arguments("false-auto")]
    [Arguments("false-pushed")]
    [Arguments("folder")]
    [Arguments("reflog")]
    [Arguments("folder-auto")]
    [Arguments("reflog-auto")]
    [Arguments("replacement-auto")]
    public async Task C2908_Absent_tree_still_requires_registration_and_publication(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var coldReset = shape.StartsWith("ws26", StringComparison.Ordinal);
        if (coldReset)
        {
            (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released");
            if (!OperatingSystem.IsLinux())
            {
                await pool.MaintainAsync(ct);
                return;
            }

            File.WriteAllText(Path.Combine(GitDir(lease.Path), "logs", "HEAD"), "");
            var fifo = Path.Combine(lease.Path, "bin", "Debug", "pipe");
            Directory.CreateDirectory(Path.GetDirectoryName(fifo)!);
            using (var mkfifo = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("mkfifo", [fifo]) { UseShellExecute = false })!)
            {
                mkfifo.WaitForExit();
                mkfifo.ExitCode.ShouldBe(0);
            }

            (await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(
                Guid.NewGuid(), [lease.SlotId], false, "rc", "probe"), ct)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("quarantined");
            File.Delete(fifo);
        }
        else
        {
            if (OperatingSystem.IsLinux())
                Git(lease.Path, "checkout", "-q", "--detach");
            await QuarantineSettledAsync(lease, pool, scans, ct);
            if (!OperatingSystem.IsLinux())
            {
                await pool.MaintainAsync(ct);
                AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
                return;
            }
        }

        var registration = GitDir(lease.Path);
        var folder = shape is "folder" or "folder-auto";
        var cut = folder ? "after-quarantine-intent"
            : shape.StartsWith("false", StringComparison.Ordinal) ? "before-quarantine-unlink-receipt"
            : "after-quarantine-worktree-unlink";
        pool.PhaseCut = phase =>
        {
            if (phase == cut)
                throw new InvalidOperationException(phase);
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct))).Message.ShouldBe(cut);
        Directory.Exists(lease.Path).ShouldBe(folder);

        var ledgerPath = Path.Combine(pool.LedgerRoot, "ledger.json");
        var dirId = pool.Ledger().QuarantinedDirectories.Single().DirId;
        if (shape.StartsWith("false", StringComparison.Ordinal))
            File.ReadAllText(ledgerPath).ShouldContain("\"worktreeRemoved\": false");
        else
            OmitWorktreeRemoved(ledgerPath);
        string? privateCommit = null;
        if (shape == "replacement-auto")
            File.WriteAllText(RunnerWorkspaceBindingStore.OwnerStampPath(registration), "{}");
        if (shape is "reflog" or "reflog-auto")
        {
            privateCommit = ScratchGit.CommitOnTreeOf(scratch.Clone, scratch.ShaA, "private", "c2803");
            File.AppendAllText(Path.Combine(registration, "logs", "HEAD"),
                privateCommit + " " + scratch.ShaA + " c2803 <c2803@localhost> 1700000000 +0000\treset\n");
        }

        using var restarted = scratch.Pool();
        var pushed = shape is "ws06-pushed" or "ws26-pushed" or "folder" or "reflog" or "false-pushed";
        if (!pushed)
        {
            await restarted.StartAsync(ct);
            LogGitStarts(scratch);
            if (shape is "ws06-auto" or "ws26-auto" or "false-auto" or "folder-auto")
            {
                AssertClosedOnce(restarted, dirId);
                Directory.Exists(registration).ShouldBeFalse();
                restarted.Ledger().QuarantinedDirectories.Single().AutoRemovalRegistration!.WorktreeRemoved.ShouldBe(true);
                return;
            }
            var held = restarted.Ledger().QuarantinedDirectories.Single();
            held.IsOpen.ShouldBeTrue();
            held.Outcome.ShouldBe(shape switch
            {
                "replacement-auto" => "automatic: registration_changed",
                "reflog-auto" => "automatic: commit " + privateCommit + " is not on origin",
                _ => "automatic: worktree_removal_unconfirmed",
            });
            Directory.Exists(lease.Path).ShouldBe(folder);
            File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
            return;
        }

        var result = await restarted.ReleaseQuarantineAsync(new(dirId, "Pushed", "verified"), ct);
        LogGitStarts(scratch);
        if (shape is "ws06-pushed" or "ws26-pushed" or "false-pushed" or "folder")
        {
            result.Outcome.ShouldBe("removed", result.Detail);
            Directory.Exists(registration).ShouldBeFalse();
            restarted.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("removed: verified");
            return;
        }

        result.Outcome.ShouldBe("refused", result.Detail);
        Directory.Exists(registration).ShouldBeTrue();
        File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
        if (shape == "reflog")
            result.Detail.ShouldBe("commit " + privateCommit + " is not on origin");
        else
            result.Detail.ShouldBe("worktree_removal_unconfirmed");
    }

    [Test]
    [Arguments("published")]
    [Arguments("published-pushed")]
    [Arguments("unpublished")]
    public async Task C2803_Head_on_another_branch_matches_the_recorded_commit(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        if (!OperatingSystem.IsLinux())
        {
            await QuarantineSettledAsync(lease, pool, scans, ct);
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        Git(lease.Path, "checkout", "-q", "-b", "rescue/other");
        await QuarantineSettledAsync(lease, pool, scans, ct);
        var registration = GitDir(lease.Path);
        var row = pool.Ledger().QuarantinedDirectories.Single();
        row.Head.ShouldBe(scratch.ShaA);
        row.Branch.ShouldBe(BranchA);
        File.ReadAllText(Path.Combine(registration, "HEAD")).Trim().ShouldBe("ref: refs/heads/rescue/other");
        var id = row.DirId;
        pool.PhaseCut = phase =>
        {
            if (phase == "after-quarantine-worktree-unlink")
                throw new InvalidOperationException(phase);
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct)))
            .Message.ShouldBe("after-quarantine-worktree-unlink");
        Directory.Exists(lease.Path).ShouldBeFalse();
        if (shape == "unpublished")
        {
            var commit = ScratchGit.CommitOnTreeOf(scratch.Clone, scratch.ShaA, "private", "c2803");
            ScratchGit.SetRef(scratch.Clone, "refs/heads/rescue/other", commit);
        }

        using var restarted = scratch.Pool();
        if (shape == "published-pushed")
        {
            var result = await restarted.ReleaseQuarantineAsync(new(id, "Pushed", "verified"), ct);
            result.Outcome.ShouldBe("removed", result.Detail);
            Directory.Exists(registration).ShouldBeFalse();
            return;
        }

        await restarted.StartAsync(ct);
        var held = restarted.Ledger().QuarantinedDirectories.Single();
        if (shape == "published")
        {
            held.IsOpen.ShouldBeFalse(held.Outcome);
            held.Outcome.ShouldBe("removed: automatic settled-task recheck");
            Directory.Exists(registration).ShouldBeFalse();
            return;
        }

        held.IsOpen.ShouldBeTrue();
        held.Outcome.ShouldBe("automatic: registration_changed");
        Directory.Exists(registration).ShouldBeTrue();
        File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
    }

    private static void OmitWorktreeRemoved(string ledgerPath)
    {
        var lines = File.ReadAllLines(ledgerPath);
        lines.Count(line => line.Contains("\"worktreeRemoved\"", StringComparison.Ordinal)).ShouldBe(1);
        File.WriteAllLines(ledgerPath, lines.Where(line => !line.Contains("\"worktreeRemoved\"", StringComparison.Ordinal)));
        File.ReadAllText(ledgerPath).ShouldNotContain("worktreeRemoved");
    }

    [Test]
    [Arguments("published")]
    [Arguments("branch tip")]
    [Arguments("branch reflog")]
    [Arguments("HEAD reflog")]
    [Arguments("index")]
    [Arguments("modules")]
    [Arguments("owner stamp")]
    [Arguments("lock")]
    public async Task C2744_Recover_only_the_proved_registration_after_reflog_rewrite(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        var scans = new ResetScan();
        using RunnerWorkspaceSlotPool pool = scratch.Pool(processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(a, pool, scans, ct);
        var registration = GitDir(a.Path);
        var log = Path.Combine(registration, "logs", "HEAD");
        var headLock = Path.Combine(registration, "HEAD.lock");
        pool.PhaseCut = phase =>
        {
            if (phase != "after-quarantine-worktree-unlink")
                return;
            // As git reflog expire does, lock HEAD, replace logs/HEAD, unlock.
            File.WriteAllText(headLock, "");
            File.Copy(log, log + ".lock");
            File.Move(log + ".lock", log, overwrite: true);
            File.Delete(headLock);
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        if (!OperatingSystem.IsLinux())
        {
            AssertUnsupported(row);
            return;
        }
        row.Outcome.ShouldBe("automatic: changed_since_inventory");
        row.AutoRemovalStarted.ShouldBeTrue();
        Directory.Exists(a.Path).ShouldBeFalse();
        File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();

        var expected = "registration_changed";
        switch (shape)
        {
            case "branch tip":
            case "branch reflog":
            case "HEAD reflog":
                var commit = ScratchGit.CommitOnTreeOf(scratch.Clone, scratch.ShaA, "only copy", "c2744");
                if (shape == "branch tip")
                    ScratchGit.SetRef(scratch.Clone, "refs/heads/" + BranchA, commit);
                else
                {
                    var file = shape == "HEAD reflog" ? log : Path.Combine(scratch.Clone, ".git", "logs", "refs", "heads", BranchA);
                    File.AppendAllText(file, commit + " " + scratch.ShaA + " c2744 <c2744@localhost> 1700000000 +0000\treset\n");
                    ScratchGit.RefSha(scratch.Clone, "refs/heads/" + BranchA).ShouldBe(scratch.ShaA);
                }
                expected = "commit " + commit + " is not on origin";
                break;
            case "index":
                Plant(scratch.Clone, "staged", "only copy");
                using (var repo = new Repository(scratch.Clone))
                    Commands.Stage(repo, "staged");
                File.Copy(Path.Combine(scratch.Clone, ".git", "index"), Path.Combine(registration, "index"), true);
                File.Delete(Path.Combine(scratch.Clone, "staged"));
                break;
            case "modules":
                Repository.Init(Path.Combine(registration, "modules", "private"), isBare: true);
                expected = "protected_repository";
                break;
            case "owner stamp":
                File.WriteAllText(RunnerWorkspaceBindingStore.OwnerStampPath(registration), "{}");
                break;
            case "lock":
                File.WriteAllText(headLock, "");
                break;
        }

        using var restarted = scratch.Pool();
        await restarted.StartAsync(ct);
        row = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        Console.WriteLine("C2744 " + shape + " Git starts including helpers=" +
            File.ReadLines(scratch.GitTrace).Count(line => line.Contains("\"event\":\"version\"")));
        if (shape != "published")
        {
            row.IsOpen.ShouldBeTrue();
            row.Outcome.ShouldBe("automatic: " + expected);
            File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
            if (shape == "index")
                File.ReadAllBytes(Path.Combine(registration, "index")).ShouldBe(File.ReadAllBytes(Path.Combine(scratch.Clone, ".git", "index")));
            if (shape == "modules")
                File.Exists(Path.Combine(registration, "modules", "private", "HEAD")).ShouldBeTrue();
            if (shape != "lock")
                return;
            File.Delete(headLock);
            await restarted.MaintainAsync(ct);
        }
        Directory.Exists(registration).ShouldBeFalse("no locked registration may survive successful recovery");
        AssertClosedOnce(restarted, row.DirId);
        var again = await restarted.LeaseAsync(scratch.RequestA(), ct);
        ScratchGit.HeadRef(again.Path).ShouldBe("refs/heads/" + BranchA);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2744_Legacy_intent_never_authorizes_a_missing_directory(bool manual, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(a, pool, scans, ct);
        var registration = GitDir(a.Path);
        Directory.Move(a.Path, a.Path + "-moved");
        using var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
        var state = ledger.Read();
        var row = state.QuarantinedDirectories.Single();
        row.AutoRemovalStarted = true;
        ledger.Write(state);

        if (manual)
            (await pool.ReleaseQuarantineAsync(new(row.DirId, "Removed", "checked"), ct)).Outcome.ShouldBe("refused");
        else
        {
            await pool.MaintainAsync(ct);
            ledger.Read().QuarantinedDirectories.Single().Outcome.ShouldBe(OperatingSystem.IsLinux()
                ? "automatic: worktree_removal_unconfirmed" : "automatic: protected_removal_unsupported");
        }
        ledger.Read().QuarantinedDirectories.Single().IsOpen.ShouldBeTrue();
        File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
    }

    [Test]
    [Arguments("no intent")]
    [Arguments("after-quarantine-intent")]
    [Arguments("before-quarantine-unlink-receipt")]
    [Arguments("after-quarantine-worktree-unlink")]
    [Arguments("during-quarantine-registration-removal")]
    [Arguments("after-quarantine-registration-removal")]
    public async Task C2908_Restart_requires_intent_and_proven_absence(string cut, CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/git-events";
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(a, pool, scans, ct);
        var registration = GitDir(a.Path);
        var id = pool.Ledger().QuarantinedDirectories.Single().DirId;
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }
        if (cut == "no intent")
            Directory.Move(a.Path, a.Path + "-moved");
        else
        {
            pool.PhaseCut = phase =>
            {
                if (phase != cut)
                    return;
                if (cut == "during-quarantine-registration-removal")
                {
                    // Leave just the kind of partial inventory that a cut between unlinks produces.
                    File.Delete(Path.Combine(registration, "gitdir"));
                    File.Delete(Path.Combine(registration, "HEAD"));
                    File.Delete(Path.Combine(registration, "logs", "HEAD"));
                }
                throw new InvalidOperationException(cut);
            };
            (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct))).Message.ShouldBe(cut);
            pool.Ledger().QuarantinedDirectories.Single().AutoRemovalStarted.ShouldBeTrue();
            Directory.Exists(a.Path).ShouldBe(cut == "after-quarantine-intent");
            Directory.Exists(registration).ShouldBe(cut != "after-quarantine-registration-removal");
        }

        using var restarted = scratch.Pool();
        await restarted.StartAsync(ct);
        await restarted.MaintainAsync(ct);
        var row = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        Console.WriteLine("C2744 " + cut + " Git starts including helpers=" +
            File.ReadLines(scratch.GitTrace).Count(line => line.Contains("\"event\":\"version\"")));
        if (cut == "no intent")
        {
            row.IsOpen.ShouldBeTrue();
            row.Outcome.ShouldBe("automatic: identity");
            File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
            (await restarted.ReleaseQuarantineAsync(new(id, "Pushed", "checked"), ct)).Outcome.ShouldBe("refused");
            return;
        }
        Directory.Exists(registration).ShouldBeFalse();
        AssertClosedOnce(restarted, id);
    }

    // CARD-2910. A removal that stopped with the folder still present is continued on the next sweep.
    [Test]
    [Arguments("before-unlink")]
    [Arguments("middle")]
    public async Task C2910_Later_sweep_continues_an_interrupted_removal(string step, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        if (step == "middle")
            Plant(lease.Path, "bin/partial.txt", "ignored residue");
        var id = await InterruptBeforeUnlinkAsync(scratch, pool, lease.Path, ct);
        if (step == "middle")
        {
            File.Delete(Path.Combine(lease.Path, "bin", "partial.txt"));
            File.Exists(Path.Combine(lease.Path, "a.txt")).ShouldBeTrue();
        }

        var registration = GitDir(lease.Path);
        using var restarted = scratch.Pool();
        await restarted.MaintainAsync(ct);
        Directory.Exists(lease.Path).ShouldBeFalse();
        Directory.Exists(registration).ShouldBeFalse();
        AssertClosedOnce(restarted, id);
    }

    // CARD-2910. Each missing proof keeps the quarantine and names that proof.
    [Test]
    [Arguments("unpublished")]
    [Arguments("dirty")]
    [Arguments("holder")]
    [Arguments("path")]
    [Arguments("link")]
    [Arguments("registration-gone")]
    [Arguments("holder-absent")]
    public async Task C2910_Missing_proof_keeps_the_interrupted_removal(string proof, CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        var registration = GitDir(lease.Path);
        if (proof == "holder-absent")
        {
            pool.PhaseCut = phase =>
            {
                if (phase == "after-quarantine-worktree-unlink")
                    throw new InvalidOperationException(phase);
            };
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
            (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct)))
                .Message.ShouldBe("after-quarantine-worktree-unlink");
            Directory.Exists(lease.Path).ShouldBeFalse();
        }
        else
            await InterruptBeforeUnlinkAsync(scratch, pool, lease.Path, ct);

        var kept = lease.Path + "-kept";
        switch (proof)
        {
            case "unpublished":
                var commit = ScratchGit.CommitOnTreeOf(scratch.Clone, scratch.ShaA, "private", "c2910");
                File.AppendAllText(Path.Combine(registration, "logs", "HEAD"),
                    commit + " " + scratch.ShaA + " c2910 <c2910@localhost> 1700000000 +0000\treset\n");
                break;
            case "dirty":
                Plant(lease.Path, "only-copy.txt", "not published");
                break;
            case "path":
                Directory.Move(lease.Path, kept);
                Directory.CreateDirectory(lease.Path);
                break;
            case "link":
                Directory.Move(lease.Path, kept);
                Directory.CreateSymbolicLink(lease.Path, kept);
                break;
            case "registration-gone":
                Antiphon.Tests.TestHelpers.ReadOnlyDirectory.Delete(registration);
                break;
        }

        using var restarted = scratch.Pool(processes: proof is "holder" or "holder-absent" ? new HoldingScan() : null);
        await restarted.MaintainAsync(ct);
        var row = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        row.Outcome.ShouldBe(proof switch
        {
            "unpublished" => "automatic: unpushed_or_history_unknown",
            "dirty" => "automatic: dirty_or_status_unknown",
            "holder" or "holder-absent" => "automatic: holders",
            _ => "automatic: identity",
        });
        if (proof == "holder-absent")
            File.Exists(Path.Combine(registration, "HEAD")).ShouldBeTrue();
        else if (proof is "path" or "link")
            File.Exists(Path.Combine(kept, "a.txt")).ShouldBeTrue();
        else
            File.Exists(Path.Combine(lease.Path, "a.txt")).ShouldBeTrue();
        Directory.Exists(registration).ShouldBe(proof != "registration-gone");
    }

    [Test]
    public async Task C2910_A_second_sweep_does_not_remove_during_the_first(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        var id = pool.Ledger().QuarantinedDirectories.Single().DirId;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        pool.PhaseCut = phase =>
        {
            if (phase != "before-quarantine-removal")
                return;
            entered.TrySetResult();
            release.Wait(ct);
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        var first = Task.Run(() => pool.MaintainAsync(ct), ct);
        using var secondStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? second = null;
        try
        {
            await entered.Task.WaitAsync(ct);
            second = pool.MaintainAsync(secondStop.Token);
            await second.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var held = pool.Ledger().QuarantinedDirectories.Single();
            held.IsOpen.ShouldBeTrue();
            held.Outcome.ShouldBe("automatic: removal_in_progress");
            Directory.Exists(lease.Path).ShouldBeTrue();
            File.Exists(Path.Combine(lease.Path, "a.txt")).ShouldBeTrue();
        }
        finally
        {
            release.Set();
            secondStop.Cancel();
            await first;
            if (second is not null)
                try { await second; } catch (OperationCanceledException) { }
        }

        Directory.Exists(lease.Path).ShouldBeFalse();
        AssertClosedOnce(pool, id);
    }

    // CARD-2910. A removal that already deleted tracked files, including .gitignore, is finished
    // on the next sweep. Build output left behind is not untracked work once .gitignore is back.
    [Test]
    public async Task C2910_Half_deleted_tracked_files_finish_on_the_next_sweep(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        var id = await InterruptBeforeUnlinkAsync(scratch, pool, lease.Path, ct);
        foreach (var relative in Git(lease.Path, "ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            File.Delete(Path.Combine(lease.Path, relative));
        Plant(lease.Path, "bin/partial.txt", "build");
        File.Exists(Path.Combine(lease.Path, "a.txt")).ShouldBeFalse();
        File.Exists(Path.Combine(lease.Path, ".gitignore")).ShouldBeFalse();
        var registration = GitDir(lease.Path);

        using var restarted = scratch.Pool();
        await restarted.MaintainAsync(ct);
        Directory.Exists(lease.Path).ShouldBeFalse();
        Directory.Exists(registration).ShouldBeFalse();
        AssertClosedOnce(restarted, id);
        var restore = scratch.Argv.Where(args => args.Contains("checkout-index")).ToArray();
        restore.ShouldNotBeEmpty();
        restore.ShouldAllBe(args => args.Contains("--all") && args.Contains("core.hooksPath=/dev/null")
            && !args.Contains("-f") && !args.Contains("--force"));
    }

    // CARD-2910. A file the removal deleted and a person wrote again is not overwritten.
    [Test]
    public async Task C2910_Rewritten_deleted_file_stays_dirty(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        await InterruptBeforeUnlinkAsync(scratch, pool, lease.Path, ct);
        var rewritten = Path.Combine(lease.Path, "a.txt");
        File.Delete(rewritten);
        File.WriteAllText(rewritten, "rewritten by a person");

        using var restarted = scratch.Pool();
        await restarted.MaintainAsync(ct);
        var row = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        row.Outcome.ShouldBe("automatic: dirty_or_status_unknown");
        File.ReadAllText(rewritten).ShouldBe("rewritten by a person");
        Directory.Exists(GitDir(lease.Path)).ShouldBeTrue();
    }

    // CARD-2910. checkout-index must not write a missing tracked file through a parent that is now a link.
    [Test]
    public async Task C2910_Linked_parent_is_not_written_through(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ResetScan();
        using var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await QuarantineSettledAsync(lease, pool, scans, ct);
        if (!OperatingSystem.IsLinux())
        {
            await pool.MaintainAsync(ct);
            AssertUnsupported(pool.Ledger().QuarantinedDirectories.Single());
            return;
        }

        await InterruptBeforeUnlinkAsync(scratch, pool, lease.Path, ct);
        var parent = Path.Combine(lease.Path, "src", "P");
        var outside = Path.Combine(scratch.Root, "outside-c2910");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "sentinel");
        File.Delete(Path.Combine(parent, "P.csproj"));
        Directory.Delete(parent);
        Directory.CreateSymbolicLink(parent, outside);

        using var restarted = scratch.Pool();
        await restarted.MaintainAsync(ct);
        File.Exists(Path.Combine(outside, "P.csproj")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(outside, "keep.txt")).ShouldBe("sentinel");
        Directory.Exists(lease.Path).ShouldBeTrue();
        var row = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        File.Exists(Path.Combine(lease.Path, "a.txt")).ShouldBeTrue();
    }

    private static async Task<string> InterruptBeforeUnlinkAsync(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, string path, CancellationToken ct)
    {
        pool.PhaseCut = phase =>
        {
            if (phase == "after-quarantine-intent")
                throw new InvalidOperationException(phase);
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        (await Should.ThrowAsync<InvalidOperationException>(() => pool.MaintainAsync(ct))).Message.ShouldBe("after-quarantine-intent");
        Directory.Exists(path).ShouldBeTrue();
        var row = pool.Ledger().QuarantinedDirectories.Single();
        row.AutoRemovalStarted.ShouldBeTrue();
        return row.DirId;
    }

    private static void AssertClosedOnce(RunnerWorkspaceSlotPool pool, string id)
    {
        var state = pool.Ledger();
        var row = state.QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeFalse(row.Outcome);
        row.Outcome.ShouldBe("removed: automatic settled-task recheck");
        row.Disposition.ShouldBe("Pushed");
        state.Attention.Where(item => item.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(id);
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
            row.Error.ShouldContain(scans.Complete ? "lingering: pid=" : "scan incomplete");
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
        public int HolderPid { get; init; } = 4242;
        public bool Complete { get; init; }

        public void Arm(string path, bool namedHolder) => (_path, _calls, _namedHolder) = (path, 0, namedHolder);
        public void Clear() => _path = null;

        public HolderScan Scan(string path) => path == _path && ++_calls > 1
            ? new(Complete, _namedHolder ? [new WorkspaceSlotHolder(HolderPid, "fixture", "cwd")] : [])
            : new(true, []);

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }

    private sealed class HoldingScan : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        public HolderScan Scan(string path) => new(true, [new WorkspaceSlotHolder(7, "fixture", "cwd")]);
        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }
}
