using System.Diagnostics;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

/// <summary>CARD-0824 S1 CP-8. Re-homing on injected filesystem failures, the loop guard and quarantine exits.</summary>
// CARD-1722: n=5 Linux per-case p95 <= 2.665s; max(60s Git floor, 2*p95).
// Full measured table: 2026-11-06-ab37b2cf-git-timeout-budgets plan; Windows rc collection pending.
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
[NativeLinuxOnly("CARD-0824 Linux-only by construction: S1 workspace slots are Linux/server2 only and the git fault seam runs /bin/sh")]
public sealed class C0824WorkspaceSlotRehomeTests
{
    private const string Eacces = "warning: failed to remove src/a: Permission denied";
    private const string QuarantineChildRoot = "ANTIPHON_C2126_QUARANTINE_CHILD_ROOT";

    private static GitFault CleanupInventoryFailure(string path, string detail) =>
        new((cwd, args) => cwd == path && args.Contains("status") && args.Contains("--ignored=matching"), detail);

    [Test]
    [Arguments("EACCES")]
    [Arguments("ENAMETOOLONG")]
    [Arguments("EBUSY")]
    public async Task C0824_InjectedFsFailureQuarantinesAndRehomes(string errno, CancellationToken ct)
    {
        // V-34. The old directory is kept, locked and reported; the slot moves to ws-01-d2 under the same id.
        var stderr = errno switch
        {
            "EACCES" => Eacces,
            "ENAMETOOLONG" => "fatal: cannot create directory at 'src/very/long': File name too long",
            _ => "warning: failed to remove bin/x.dll: Device or resource busy",
        };
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Faults.Add(CleanupInventoryFailure(a.Path, stderr));
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");

        Directory.Exists(a.Path).ShouldBeTrue("old directory exists");
        var list = Git(scratch.Clone, "worktree", "list", "--porcelain");
        list.ShouldContain("worktree " + a.Path + "\n");
        list.ShouldContain("locked antiphon quarantine ws-01 filesystem");
        var ledger = pool.Ledger();
        var entry = ledger.QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(a.Path);
        entry.Class.ShouldBe("filesystem");
        entry.Error.ShouldContain(stderr);
        entry.Error.Length.ShouldBeLessThanOrEqualTo(4096);
        ledger.Attention.ShouldContain(item => item.Key == WorkspaceSlotCodes.Rehomed && item.Path == a.Path);
        var slot = ledger.Slot("ws-01").ShouldNotBeNull("slot id ws-01");
        slot.Path.ShouldBe(scratch.Slot("ws-01-d2"), "path ws-01-d2");
        ScratchGit.Head(scratch.Slot("ws-01-d2")).ShouldBe(scratch.Base);

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.SlotId.ShouldBe("ws-01");
        b.Path.ShouldBe(scratch.Slot("ws-01-d2"));
        b.Generation.ShouldBe(a.Generation + 1);
    }

    [Test]
    public async Task C0824_IdentityBrokenDirectoryRehomes(CancellationToken ct)
    {
        // V-34b. A slot whose .git file vanished (CARD-1448 shape) is quarantined at lease time.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        File.Delete(Path.Combine(a.Path, ".git"));
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldNotBe(a.Path);
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem("quarantined");
        entry.Path.ShouldBe(a.Path);
        entry.Class.ShouldBe("filesystem");
        Directory.Exists(a.Path).ShouldBeTrue();
    }

    [Test]
    public async Task C0824_SharingViolationViaFileSystemSeam(CancellationToken ct)
    {
        // V-34c. A sharing violation on the evidence copy re-homes the slot; the source stays in place.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, ".antiphon/reports/r.md", "evidence");
        scratch.FileSystem.CopyFault = path => path.EndsWith(".antiphon/reports/r.md", StringComparison.Ordinal)
            ? new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020))
            : null;
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Class.ShouldBe("filesystem");
        File.ReadAllText(Path.Combine(a.Path, ".antiphon/reports/r.md")).ShouldBe("evidence");
        pool.Ledger().Slot("ws-01")!.Path.ShouldBe(scratch.Slot("ws-01-d2"));
    }

    [Test]
    public async Task C0824_ReplacementFailureMarksOnlySlotFailed(CancellationToken ct)
    {
        // V-35a. Both replacement directories fail: only ws-01 is Failed; a base slot and an overflow still lease.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings => settings.Headroom = 0), capacity: 1);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Faults.Add(CleanupInventoryFailure(a.Path, Eacces));
        foreach (var leaf in new[] { "ws-01-d2", "ws-01-d3" })
        {
            var target = scratch.Slot(leaf);
            scratch.Faults.Add(new GitFault((_, args) => args is ["-c", "core.longpaths=true", "worktree", "add", ..] && args.Contains(target),
                "fatal: could not create directory of '" + target + "': Permission denied"));
        }

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        var ledger = pool.Ledger();
        ledger.Slot("ws-01")!.State.ShouldBe(WorkspaceSlotStates.Failed);
        ledger.Attention.ShouldContain(item => item.Key == WorkspaceSlotCodes.RehomeFailed && item.SlotId == "ws-01");
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.SlotId.ShouldBe("ws-02", "ws-02 leases");
        var c = await pool.LeaseAsync(scratch.RequestC(), ct);
        c.SlotId.ShouldBe("ws-03");
        pool.Ledger().Slot("ws-03")!.CreatedAs.ShouldBe("overflow");
    }

    [Test]
    public async Task C0824_RehomeLoopGuardRetiresSlot(CancellationToken ct)
    {
        // V-35b. More than MaxRehomesPerSlotPerDay re-homes in 24 h retire the slot id.
        using var scratch = Create();
        var pool = scratch.Pool();
        for (var i = 0; i < 4; i++)
        {
            var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
            lease.SlotId.ShouldBe("ws-01");
            scratch.Faults.Add(CleanupInventoryFailure(lease.Path, Eacces));
            (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
            scratch.Clock.Advance(TimeSpan.FromHours(1));
        }

        var ledger = pool.Ledger();
        ledger.Slot("ws-01")!.State.ShouldBe(WorkspaceSlotStates.Retired, "the slot retired");
        ledger.Attention.ShouldContain(item => item.Key == WorkspaceSlotCodes.Retired && item.SlotId == "ws-01");
        var next = await pool.LeaseAsync(scratch.RequestB(), ct);
        next.SlotId.ShouldNotBe("ws-01");
    }

    [Test]
    public async Task C0824_QuarantinedDirectoryBoundHoldsPool(CancellationToken ct)
    {
        // V-51. Five open quarantined directories (more than four) hold the pool.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.MaxQuarantinedDirectories = 4;
            settings.MaxRehomesPerSlotPerDay = 10;
        }));
        for (var i = 0; i < 5; i++)
        {
            var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
            scratch.Faults.Add(CleanupInventoryFailure(lease.Path, Eacces));
            (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        }

        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(5);
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
        refusal.Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task C2126_Settled_quarantine_requires_execution_and_preserves_nested_repository(
        bool execute, bool hasNestedRepository, CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.AutoReleaseVerifiedQuarantines = execute;
        }));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Path.Combine(lease.Path, "nested");
        if (hasNestedRepository)
        {
            Directory.CreateDirectory(nested);
            Git(nested, "init", "-q");
            Plant(nested, "only-copy", "unpublished");
        }
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "fixture", "cwd")] : [];
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];

        await pool.MaintainAsync(ct);

        if (hasNestedRepository)
        {
            File.Exists(Path.Combine(nested, "only-copy")).ShouldBeTrue("the nested work must survive recheck");
            File.ReadAllText(Path.Combine(nested, "only-copy")).ShouldBe("unpublished");
            Directory.Exists(Path.Combine(nested, ".git")).ShouldBeTrue();
        }
        Directory.Exists(lease.Path).ShouldBeTrue("automatic recheck has no authority over this tree");
        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.IsOpen.ShouldBeTrue();
        held.Outcome.ShouldBe(execute ? "automatic: nested_dirty" : "automatic: auto_release_disabled");
    }

    [Test]
    public async Task C2505_SettledQuarantineWithBuildGitNamesAutoReleases(CancellationToken ct)
    {
        // CARD-2505 D-1: disposal of a settled quarantine no longer refuses build output named refs or *.Git.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.ScheduledExecute = true;
        }));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "tests/P/bin/Debug/net9.0/refs/x.dll", "dll");
        Plant(lease.Path, "bin-launcher/obj/Antiphon.Checkpoints.Git/a.dll", "dll");
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "fixture", "cwd")] : [];
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];

        await pool.MaintainAsync(ct);

        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.Outcome.ShouldNotBe("automatic: protected_repository");
        held.IsOpen.ShouldBeFalse(held.Outcome);
        Directory.Exists(lease.Path).ShouldBeFalse("the settled quarantine's worktree is disposed");
    }

    // CARD-2440. A clean refusal (the 2026-12-13 `clean: protected_repository` rows) is planted as a FIFO under build
    // output: the clean refuses it as unproven_content, and deleting it stands in for the cause going away.
    private static void MakeFifo(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [path]) { UseShellExecute = false })!;
        mkfifo.WaitForExit();
        mkfifo.ExitCode.ShouldBe(0);
    }

    [Test]
    public async Task C2440_ColdResetCleanRefusalQuarantineAutoReleases(CancellationToken ct)
    {
        // CARD-2440 (b): a cold reset's own clean-refusal quarantine no longer holds the pool once the cause is gone.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.ScheduledExecute = true;
            settings.MaxQuarantinedDirectories = 0;
        }));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released");
        var fifo = Path.Combine(lease.Path, "bin", "Debug", "pipe");
        MakeFifo(fifo);

        var reset = await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(),
            [lease.SlotId], false, "rc", "rc qualification"), ct);

        reset.Slots.ShouldHaveSingleItem().Outcome.ShouldBe("quarantined");
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        (row.Class, row.Reason).ShouldBe(("filesystem", "cold-reset"));
        row.Error.ShouldStartWith("clean: unproven_content");
        row.TaskId.ShouldBeNull("a cold reset runs on a Free slot");
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);

        await pool.MaintainAsync(ct);
        File.Exists(Path.Combine(lease.Path, "bin", "Debug", "pipe")).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("automatic: unproven_content",
            "the recheck runs and holds while the refused entry remains");

        File.Delete(fifo);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var closed = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        closed.IsOpen.ShouldBeFalse(closed.Outcome);
        closed.Disposition.ShouldBe("Pushed");
        Directory.Exists(lease.Path).ShouldBeFalse("the quarantined cold-reset directory is disposed");
        Git(scratch.Clone, "worktree", "list", "--porcelain").ShouldNotContain("worktree " + lease.Path + "\n");
        pool.Ledger().Attention.ShouldContain(entry => entry.Key == WorkspaceSlotCodes.QuarantineAutoReleased
            && entry.Detail == closed.DirId);
        (await pool.LeaseAsync(scratch.RequestB(), ct)).SlotId.ShouldBe(lease.SlotId, "the pool is no longer degraded");
    }

    [Test]
    public async Task C2440_ColdResetQuarantineHoldsLaterWork(CancellationToken ct)
    {
        // CARD-2440 (b) guard: the automatic recheck re-proves custody; a cold-reset row carries no authority of its own.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released");
        MakeFifo(Path.Combine(lease.Path, "bin", "pipe"));
        (await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(),
            [lease.SlotId], false, "rc", "rc qualification"), ct)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("quarantined");
        File.Delete(Path.Combine(lease.Path, "bin", "pipe"));

        Plant(lease.Path, "untracked.txt", "only copy");
        await pool.MaintainAsync(ct);
        File.ReadAllText(Path.Combine(lease.Path, "untracked.txt")).ShouldBe("only copy");
        pool.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("automatic: dirty_or_status_unknown");

        ScratchGit.CommitPath(lease.Path, "untracked.txt", "only copy", "c2440");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        File.ReadAllText(Path.Combine(lease.Path, "untracked.txt")).ShouldBe("only copy");
        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.Outcome.ShouldBe("automatic: unpushed_or_history_unknown");
        held.IsOpen.ShouldBeTrue();
    }

    [Test]
    public async Task C2440_SettledReleaseCleanRefusalAutoReleases(CancellationToken ct)
    {
        // CARD-2440: the ordinary settled releases of 2026-12-13 (filesystem/reset `clean: ...`) recheck too.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var fifo = Path.Combine(lease.Path, "bin-c2440", "pipe");
        MakeFifo(fifo);
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        (row.Class, row.Reason).ShouldBe(("filesystem", "reset"));
        row.Error.ShouldStartWith("clean: unproven_content");
        row.SettledLeaseGeneration.ShouldBe(lease.Generation);

        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("automatic: unproven_content");
        File.Delete(fifo);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        var closed = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        closed.IsOpen.ShouldBeFalse(closed.Outcome);
        Directory.Exists(lease.Path).ShouldBeFalse();
    }


    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2126_Quarantine_restart_only_removes_the_original_registration(bool replaceRegistration, CancellationToken ct)
    {
        var settings = Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.ScheduledExecute = true;
            settings.IdleRetireHours = 0;
        });
        if (Environment.GetEnvironmentVariable(QuarantineChildRoot) is { } childRoot)
        {
            var service = new RunnerWorkspaceService(Path.Combine(childRoot, "repo"), Path.Combine(childRoot, "work"),
                Path.Combine(childRoot, "origin"), Process.Start, publishedBranch: "main");
            var interrupted = new RunnerWorkspaceSlotPool(service, settings, 2,
                processes: new FakeProcesses(), disk: new FakeDisk());
            interrupted.PhaseCut = phase =>
            {
                if (phase != "after-quarantine-worktree-unlink")
                    return;
                File.WriteAllText(Path.Combine(childRoot, "after-worktree-unlink"), "ready");
                Thread.Sleep(Timeout.Infinite);
            };
            await interrupted.MaintainAsync(ct);
            var held = interrupted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Outcome;
            throw new InvalidOperationException("The disposal child did not reach the crash boundary: " + held);
        }

        using var scratch = Create();
        var pool = scratch.Pool(settings);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var registration = GitDir(lease.Path);
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "fixture", "cwd")] : [];
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];
        var sibling = await pool.LeaseAsync(scratch.RequestB(), ct);
        var siblingRegistration = GitDir(sibling.Path);
        Plant(sibling.Path, "untouched", "sibling worktree");
        var siblingGitDir = File.ReadAllText(Path.Combine(siblingRegistration, "gitdir"));

        var childStart = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = scratch.Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        childStart.ArgumentList.Add(typeof(C0824WorkspaceSlotRehomeTests).Assembly.Location);
        childStart.ArgumentList.Add("--treenode-filter");
        childStart.ArgumentList.Add("/*/*/C0824WorkspaceSlotRehomeTests/C2126_Quarantine_restart_only_removes_the_original_registration");
        childStart.Environment[QuarantineChildRoot] = scratch.Root;
        childStart.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        childStart.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(scratch.Root, "empty.gitconfig");
        using var child = Process.Start(childStart)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        var marker = Path.Combine(scratch.Root, "after-worktree-unlink");
        try
        {
            using var reached = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reached.CancelAfter(TimeSpan.FromSeconds(30));
            while (!File.Exists(marker) && !child.HasExited)
                await Task.Delay(25, reached.Token);
            if (child.HasExited)
                throw new InvalidOperationException("Disposal child exited before the boundary: " + await stdout + await stderr);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        child.ExitCode.ShouldBe(137, "the disposal process was killed at the boundary");
        Directory.Exists(lease.Path).ShouldBeFalse();
        File.Exists(Path.Combine(registration, "locked")).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();

        if (replaceRegistration)
        {
            // Keep the original inode allocated and reproduce the back-pointer at the same path.
            var original = Path.Combine(scratch.Root, "original-registration");
            Directory.Move(registration, original);
            Directory.CreateDirectory(registration);
            foreach (var file in Directory.EnumerateFiles(original))
                File.Copy(file, Path.Combine(registration, Path.GetFileName(file)));
            Plant(registration, "only-copy", "replacement registration");
        }

        var restarted = scratch.Pool(settings);
        await restarted.StartAsync(ct);

        var quarantine = restarted.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        File.ReadAllText(Path.Combine(sibling.Path, "untouched")).ShouldBe("sibling worktree");
        File.ReadAllText(Path.Combine(siblingRegistration, "gitdir")).ShouldBe(siblingGitDir);
        if (replaceRegistration)
        {
            quarantine.IsOpen.ShouldBeTrue();
            File.ReadAllText(Path.Combine(registration, "only-copy")).ShouldBe("replacement registration");
            quarantine.Outcome.ShouldBe("automatic: registration_changed");
        }
        else
        {
            Directory.Exists(registration).ShouldBeFalse("startup must finish removing the originally proved registration");
            quarantine.IsOpen.ShouldBeFalse();
            quarantine.Disposition.ShouldBe("Pushed");
        }
    }

    [Test]
    public async Task C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean(CancellationToken ct)
    {
        using var scratch = Create();
        var settings = Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.MaxQuarantinedDirectories = 0;
        });
        var pool = scratch.Pool(settings);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "result.txt", "task result");
        ScratchGit.CommitPath(lease.Path, "result.txt", "task result", "c0824");
        ScratchGit.Push(lease.Path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        Plant(lease.Path, ".antiphon/reports/task.md", "task evidence");
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "sleep", "cwd")] : [];

        var payload = JsonSerializer.SerializeToElement(new
        {
            slotId = lease.SlotId,
            generation = lease.Generation,
            taskId = TaskA,
            taskSettled = true,
        });
        var release = payload.Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json)!;
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("quarantined");
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("already_free");
        var snapshot = QuarantineSnapshot.Capture(pool.Ledger(), lease.Path, TaskA, lease.Generation);
        var dirId = snapshot.Id;
        pool.Dispose();

        // A fresh runner must retain both the release authority and the work while holders remain.
        pool = scratch.Pool(settings);
        pool.Settings.ScheduledExecute.ShouldBeFalse();
        await pool.StartAsync(ct);
        Directory.Exists(lease.Path).ShouldBeTrue();
        var holderOutcome = pool.Ledger().QuarantinedDirectories.Single().Outcome;
        scratch.Processes.Holders = _ => [];

        Plant(lease.Path, "local.txt", "only copy");
        ScratchGit.CommitPath(lease.Path, "local.txt", "local result", "c0824");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        File.ReadAllText(Path.Combine(lease.Path, "local.txt")).ShouldBe("only copy");
        var unpublishedOutcome = pool.Ledger().QuarantinedDirectories.Single().Outcome;

        ScratchGit.Push(lease.Path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        Plant(lease.Path, "dirty.txt", "untracked work");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        File.ReadAllText(Path.Combine(lease.Path, "dirty.txt")).ShouldBe("untracked work");
        var dirtyOutcome = pool.Ledger().QuarantinedDirectories.Single().Outcome;
        File.Delete(Path.Combine(lease.Path, "dirty.txt"));

        // The local origin refs already know the push, but a failed fresh fetch grants no authority.
        scratch.Faults.Add(new GitFault((_, args) => args is ["-c", "core.longpaths=true", "fetch", "--atomic", ..],
            "fatal: origin unavailable"));
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        Directory.Exists(lease.Path).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("automatic: origin_unavailable");

        // Exhaust the allowance only in the final holder scan, after both inventories.
        var finalScans = 0;
        pool.PhaseCut = phase =>
        {
            if (phase != "before-quarantine-removal") return;
            scratch.Processes.Holders = path =>
            {
                if (path == lease.Path)
                {
                    finalScans++;
                    scratch.Clock.Advance(TimeSpan.FromSeconds(20));
                }
                return [];
            };
        };
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        try { await pool.MaintainAsync(ct); }
        finally
        {
            pool.PhaseCut = null;
            scratch.Processes.Holders = _ => [];
        }
        finalScans.ShouldBe(1);
        var interrupted = snapshot.Single(pool.Ledger());
        interrupted.AutoRemovalStarted.ShouldBeFalse();
        snapshot.AssertHeld(interrupted, QuarantineSnapshot.BudgetHold, scratch.Clock.GetUtcNow());
        File.ReadAllText(Path.Combine(lease.Path, ".antiphon/reports/task.md")).ShouldBe("task evidence");
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
        refusal.Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);

        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var state = pool.Ledger();
        snapshot.AssertClosed(state, scratch.Clock.GetUtcNow());
        var closed = state.QuarantinedDirectories.ShouldHaveSingleItem();
        closed.IsOpen.ShouldBeFalse("a settled, holder-free, published and clean directory must close without an operator");
        closed.Disposition.ShouldBe("Pushed");
        closed.Outcome.ShouldNotBeNull().ShouldContain("automatic");
        holderOutcome.ShouldStartWith("automatic: holders");
        unpublishedOutcome.ShouldStartWith("automatic: unpushed");
        dirtyOutcome.ShouldStartWith("automatic: dirty");
        Directory.Exists(lease.Path).ShouldBeFalse();
        Git(scratch.Clone, "worktree", "list", "--porcelain").ShouldNotContain("worktree " + lease.Path + "\n");
        File.ReadAllText(Path.Combine(pool.RetainedRoot, TaskA.ToString("N"), lease.Generation.ToString(),
            ".antiphon", "reports", "task.md")).ShouldBe("task evidence");
        state.Attention.ShouldContain(entry => entry.Detail != null && entry.Detail.Contains(dirId)
            && entry.Key == WorkspaceSlotCodes.QuarantineAutoReleased);
        var next = await pool.LeaseAsync(scratch.RequestB(), ct);
        next.SlotId.ShouldBe(lease.SlotId);
        next.Path.ShouldNotBe(lease.Path);

        // A drain or an old server can release a lease without certifying terminal settlement.
        scratch.Processes.Holders = path => path == next.Path ? [new(4242, "sleep", "cwd")] : [];
        (await Release(pool, next, TaskB)).Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.Single(entry => entry.TaskId == TaskB).IsOpen.ShouldBeTrue();
        Directory.Exists(next.Path).ShouldBeTrue();
    }

    [Test]
    [Arguments("--assume-unchanged", "--no-assume-unchanged")]
    [Arguments("--skip-worktree", "--no-skip-worktree")]
    public async Task C2061_HiddenTrackedEditsHoldQuarantine(string hide, string reveal, CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.ScheduledExecute = true;
        }));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "sleep", "cwd")] : [];
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];

        ScratchGit.UpdateIndex(lease.Path, hide, "a.txt");
        Plant(lease.Path, "a.txt", "only copy");
        Git(lease.Path, "status", "--porcelain").ShouldBeEmpty();
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.IsOpen.ShouldBeTrue("a tracked edit hidden from status must keep the quarantine open");
        held.Outcome.ShouldBe("automatic: dirty_or_status_unknown");
        File.ReadAllText(Path.Combine(lease.Path, "a.txt")).ShouldBe("only copy");

        ScratchGit.UpdateIndex(lease.Path, reveal, "a.txt");
        Git(lease.Path, "restore", "a.txt");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Disposition.ShouldBe("Pushed");
    }

    [Test]
    public async Task C2061_HiddenSubmoduleEditHoldsQuarantine(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.ScheduledExecute = true;
        }));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Git(lease.Path, "-c", "protocol.file.allow=always", "submodule", "add", scratch.Origin, "child");
        Git(lease.Path, "commit", "-m", "add submodule");
        ScratchGit.Push(lease.Path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "sleep", "cwd")] : [];
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];

        var child = Path.Combine(lease.Path, "child");
        ScratchGit.UpdateIndex(child, "--skip-worktree", "README.md");
        Plant(child, "README.md", "only copy");
        Git(lease.Path, "-c", "core.fsmonitor=false", "status", "--porcelain", "--ignore-submodules=none").ShouldBeEmpty();

        await pool.MaintainAsync(ct);

        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.IsOpen.ShouldBeTrue("the child index can hide the only copy of a tracked edit");
        held.Outcome.ShouldBe("automatic: dirty_or_status_unknown");
        File.ReadAllText(Path.Combine(child, "README.md")).ShouldBe("only copy");
    }

    [Test]
    public async Task C2061_UnreadableTaskBranchHoldsQuarantine(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.ScheduledExecute = true;
        }));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "sleep", "cwd")] : [];
        (await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct))
            .Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];

        // A published detached HEAD does not account for a distinct tip of the recorded task branch.
        ScratchGit.DetachAt(lease.Path, scratch.ShaA);
        var branchRef = "refs/heads/" + BranchA;
        var unpublished = ScratchGit.CommitOnTreeOf(lease.Path, scratch.ShaA, "unpublished tip", "c0824");
        ScratchGit.SetRef(lease.Path, branchRef, unpublished);
        var unreadable = new GitFault((directory, args) => directory == lease.Path
            && args[^1] == branchRef && args[2] is "rev-parse" or "show-ref",
            "fatal: unable to read branch tip");
        scratch.Faults.Add(unreadable);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        unreadable.Hits.ShouldBe(1);
        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.IsOpen.ShouldBeTrue("an unreadable recorded branch tip must keep the quarantine open");
        held.Outcome.ShouldBe("automatic: unpushed_or_history_unknown");
        Directory.Exists(lease.Path).ShouldBeTrue();

        // A genuinely absent local branch is allowed after the remaining known commits are proved.
        ScratchGit.DeleteRef(lease.Path, branchRef);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Disposition.ShouldBe("Pushed");
    }

    [Test]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, false, false)]
    public async Task C2061_QuarantineRecoveryClosesOneDurableRecord(
        bool legacyReleasing, bool holderAtRestart, bool settledAuthorization, CancellationToken ct)
    {
        using var scratch = Create();
        var settings = Settings(settings =>
        {
            settings.LingerRetries = 0;
            settings.ScheduledExecute = true;
            settings.MaxQuarantinedDirectories = 0;
        });
        var pool = scratch.Pool(settings);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "sleep", "cwd")] : [];
        pool.PhaseCut = phase =>
        {
            if (phase == "quarantine-recorded")
                throw new InvalidOperationException("restart after quarantine write");
        };
        var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
            pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct));
        failure.Message.ShouldBe("restart after quarantine write");
        var dirId = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().DirId;

        if (legacyReleasing)
        {
            // Before the combined write, a crash could leave the quarantine recorded
            // while the slot was still Releasing and had not counted this re-home.
            var ledger = new RunnerWorkspaceSlotLedger(pool.LedgerRoot);
            var interrupted = ledger.Read();
            var slot = interrupted.Slot(lease.SlotId)!;
            slot.State = WorkspaceSlotStates.Releasing;
            slot.Rehomes.Clear();
            if (!settledAuthorization)
                interrupted.QuarantinedDirectories[0].SettledLeaseGeneration = null;
            ledger.Write(interrupted);
        }

        if (!holderAtRestart)
            scratch.Processes.Holders = _ => [];
        pool = scratch.Pool(settings);
        await pool.StartAsync(ct);
        var rehomed = pool.Ledger();
        rehomed.QuarantinedDirectories.ShouldHaveSingleItem("startup must reuse the durable entry").DirId.ShouldBe(dirId);
        rehomed.Slot(lease.SlotId)!.Path.ShouldNotBe(lease.Path, "the old worktree already belongs to the quarantine");
        rehomed.Slot(lease.SlotId)!.Rehomes.Count.ShouldBe(1);
        scratch.Processes.Holders = _ => [];
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);

        pool = scratch.Pool(settings);
        await pool.StartAsync(ct);
        var recovered = pool.Ledger();
        var closed = recovered.QuarantinedDirectories.ShouldHaveSingleItem("crash recovery must reuse the durable entry");
        closed.DirId.ShouldBe(dirId);
        if (!settledAuthorization)
        {
            closed.IsOpen.ShouldBeTrue("recovery cannot grant automatic removal to a historical quarantine");
            Directory.Exists(lease.Path).ShouldBeTrue();
            return;
        }

        closed.Disposition.ShouldBe("Pushed");
        closed.ClosedAt.ShouldNotBeNull();
        recovered.Attention.Where(entry => entry.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(dirId);
        Directory.Exists(lease.Path).ShouldBeFalse();
        (await pool.LeaseAsync(scratch.RequestB(), ct)).SlotId.ShouldBe(lease.SlotId);
    }

    [Test]
    [Arguments("Pushed")]
    [Arguments("AcceptLoss")]
    [Arguments("Removed")]
    public async Task C0824_QuarantineReleaseDispositions(string disposition, CancellationToken ct)
    {
        // V-52. Pushed needs the work published; AcceptLoss retains the diff first; Removed retries the removal.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        switch (disposition)
        {
            case "Pushed":
                Plant(a.Path, "unpushed.txt", "work");
                ScratchGit.CommitPath(a.Path, "unpushed.txt", "unpushed", "c0824");
                break;
            case "AcceptLoss":
                File.WriteAllText(Path.Combine(a.Path, "a.txt"), "modified by A");
                Plant(a.Path, "untracked.txt", "new");
                break;
            default:
                scratch.Faults.Add(CleanupInventoryFailure(a.Path, Eacces));
                break;
        }

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        var dirId = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().DirId;
        PhoneHomeWorkspaceSlotQuarantineReleaseRequest Ask() => new(dirId, disposition, "operator checked");
        if (disposition == "Pushed")
        {
            (await pool.ReleaseQuarantineAsync(Ask(), ct)).Outcome.ShouldBe("refused");
            Directory.Exists(a.Path).ShouldBeTrue();
            ScratchGit.Push(a.Path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        }

        var retained = pool.RetainedRoot + "/quarantine/" + dirId;
        var patchBeforeRemoval = false;
        pool.PhaseCut = phase =>
        {
            if (phase == "before-quarantine-removal")
                patchBeforeRemoval = File.Exists(retained + "/diff.patch") && Directory.Exists(a.Path);
        };
        if (disposition == "Removed")
        {
            scratch.Faults.Add(new GitFault((_, args) => args is ["-c", "core.longpaths=true", "worktree", "remove", ..], "error: failed to delete: Permission denied"));
            (await pool.ReleaseQuarantineAsync(Ask(), ct)).Outcome.ShouldBe("removal_failed");
            pool.Ledger().QuarantinedDirectories.Single().IsOpen.ShouldBeTrue();
        }

        (await pool.ReleaseQuarantineAsync(Ask(), ct)).Outcome.ShouldBe("removed");
        Directory.Exists(a.Path).ShouldBeFalse();
        var entry = pool.Ledger().QuarantinedDirectories.Single();
        entry.IsOpen.ShouldBeFalse();
        entry.Disposition.ShouldBe(disposition);
        if (disposition == "AcceptLoss")
        {
            patchBeforeRemoval.ShouldBeTrue("the patch exists before the removal");
            File.ReadAllText(retained + "/diff.patch").ShouldContain("modified by A");
            File.ReadAllText(retained + "/untracked.txt").ShouldContain("untracked.txt");
        }
    }

    [Test]
    [Arguments("pushed")]
    [Arguments("Bogus")]
    [Arguments("")]
    public async Task C0824_QuarantineReleaseUnknownDispositionRefused(string disposition, CancellationToken ct)
    {
        // CARD-0824 S1 mutation survivor X31. Quarantine never deletes without a known disposition: a wrongly cased or
        // unknown one is refused before any git runs, and the entry, its lock and the directory's bytes all stay.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "dirty.txt", "only copy");
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        var dirId = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().DirId;
        var before = Tree(a.Path);
        int mark;
        lock (scratch.Argv)
            mark = scratch.Argv.Count;

        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.ReleaseQuarantineAsync(new PhoneHomeWorkspaceSlotQuarantineReleaseRequest(dirId, disposition, "operator typo"), ct));
        refusal.Message.ShouldBe("Disposition must be Pushed, AcceptLoss or Removed.");
        lock (scratch.Argv)
            scratch.Argv.Skip(mark).ShouldBeEmpty("no git ran for a refused disposition");
        Directory.Exists(a.Path).ShouldBeTrue();
        Tree(a.Path).ShouldBe(before);
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.IsOpen.ShouldBeTrue();
        entry.Disposition.ShouldBeNull();
        var list = Git(scratch.Clone, "worktree", "list", "--porcelain");
        list.ShouldContain("worktree " + a.Path + "\n");
        list.ShouldContain("locked antiphon quarantine ws-01 custody dirty", Case.Sensitive, "the quarantine lock stays");
    }

    [Test]
    public async Task C0824_UnpushedCheckFailureQuarantinesNotResets(CancellationToken ct)
    {
        // CARD-0824 S1 mutation survivor X11. The unpushed check fails closed: when `rev-list ... --not --remotes=origin`
        // fails, the release cannot prove the lease's commits are on origin, so it quarantines instead of resetting
        // away the task branch ref and the HEAD reflog that hold an unpushed commit.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "unpushed.txt", "only copy");
        ScratchGit.CommitPath(a.Path, "unpushed.txt", "unpushed", "c0824");
        var head = ScratchGit.Head(a.Path);
        var before = Tree(a.Path);
        var fault = GitFault.In(a.Path, "rev-list", "fatal: unable to read refs/remotes/origin");
        scratch.Faults.Add(fault);

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        fault.Hits.ShouldBe(1);
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(a.Path);
        entry.Class.ShouldBe("custody");
        entry.Reason.ShouldBe("unpushed");
        entry.Error.ShouldStartWith("unpushed check failed: ");
        Tree(a.Path).ShouldBe(before);
        ScratchGit.Head(a.Path).ShouldBe(head);
        ScratchGit.RefSha(a.Path, "refs/heads/" + BranchA).ShouldBe(head, "the task branch ref is kept");
        Git(a.Path, "reflog", "show", "--format=%H", "HEAD").ShouldContain(head, Case.Sensitive, "the HEAD reflog is kept");
    }

    [Test]
    [Arguments("primary")]
    [Arguments("sibling")]
    [Arguments("symlink")]
    public async Task C0824_ReleaseProvesOwnershipBeforeAnyDestructiveGit(string pointer, CancellationToken ct)
    {
        // D-1 (review 3a354688). A released slot whose .git names the PRIMARY .git or a SIBLING slot's registration,
        // or whose directory is a link to a sibling, is quarantined before any checkout, clean, update-ref or file
        // delete: the other repository's HEAD, reflog, refs and files are byte-identical afterwards.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.Extra(1), ct);
        var victimTree = scratch.Clone;
        var victimGitDir = scratch.Clone + "/.git";
        WorkspaceSlotLease? b = null;
        if (pointer != "primary")
        {
            b = await pool.LeaseAsync(scratch.Extra(2), ct);
            victimTree = b.Path;
            victimGitDir = GitDir(b.Path);
        }

        var slotTree = a.Path;
        if (pointer == "symlink")
        {
            slotTree = scratch.Root + "/aside-ws-01";
            Directory.Move(a.Path, slotTree);
            Directory.CreateSymbolicLink(a.Path, b!.Path);
        }
        else
        {
            File.WriteAllText(a.Path + "/.git", "gitdir: " + victimGitDir + "\n");
        }

        var dotGit = File.ReadAllText(slotTree + "/.git");
        var victim = Snapshot(scratch, victimGitDir, victimTree);
        var slotBefore = Tree(slotTree);

        (await Release(pool, a, ExtraTask(1))).Outcome.ShouldBe("quarantined");

        Snapshot(scratch, victimGitDir, victimTree).ShouldBe(victim, "the " + pointer + " repository is untouched");
        Tree(slotTree).ShouldBe(slotBefore, "the slot's own bytes are untouched");
        File.ReadAllText(slotTree + "/.git").ShouldBe(dotGit);
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(a.Path);
        entry.Class.ShouldBe("filesystem");
        entry.Reason.ShouldBe("identity");
        if (b is not null)
            pool.Ledger().Slot(b.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Leased, "the sibling's lease is untouched");
    }

    /// <summary>HEAD, the HEAD reflog, every ref of the shared repository and the working files of one git directory.</summary>
    private static string Snapshot(C0824SlotScratch scratch, string gitDir, string tree)
    {
        static string Bytes(string path) => File.Exists(path) ? Convert.ToHexString(File.ReadAllBytes(path)) : "<absent>";
        return string.Join("\n",
            "HEAD " + Bytes(gitDir + "/HEAD"),
            "reflog " + Bytes(gitDir + "/logs/HEAD"),
            "refs " + ScratchGit.RefListing(scratch.Clone),
            "files " + string.Join(";", Tree(tree).Select(item => item.Key + "=" + item.Value)));
    }
}
