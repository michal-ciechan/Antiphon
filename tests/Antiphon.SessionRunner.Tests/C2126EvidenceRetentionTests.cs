using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2126EvidenceRetentionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NativeLinuxOnly("CARD-2126 uses a real Linux descriptor acquired during final authority")]
    public async Task Holder_acquired_during_unlink_authority_preserves_the_entry(bool tree, CancellationToken ct)
    {
        using var scratch = new Scratch();
        var name = tree ? "c487-probe-" + Hex32() : "c487-reg-" + Hex32() + ".txt";
        var path = tree ? scratch.Entry(name, TimeSpan.FromHours(49), files: 2) : Path.Combine(scratch.Tmp, name);
        if (!tree)
        {
            File.WriteAllText(path, "fixture");
            scratch.Age(path, TimeSpan.FromHours(49));
        }
        var heldPath = tree ? Path.Combine(path, "f1.bin") : path;
        var proc = Directory.CreateDirectory(Path.Combine(scratch.Root, "proc")).FullName;
        var self = Directory.CreateDirectory(Path.Combine(proc, Environment.ProcessId.ToString())).FullName;
        Directory.CreateSymbolicLink(Path.Combine(self, "cwd"), scratch.Root);
        Directory.CreateDirectory(Path.Combine(self, "fd"));
        var sweep = scratch.Sweep(holders: new ProcWorkspaceSlotProcessProbe(proc));
        Process? holder = null;
        var checks = 0;
        sweep.CheckExecutionAsync = async (_, token) =>
        {
            if (++checks == (tree ? 3 : 2))
            {
                var start = new ProcessStartInfo("/bin/sh")
                {
                    WorkingDirectory = scratch.Root,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                };
                foreach (var arg in new[] { "-c", """exec 3<"$1"; printf 'ready\n'; exec sleep 30""", "fixture", heldPath })
                    start.ArgumentList.Add(arg);
                holder = Process.Start(start)!;
                (await holder.StandardOutput.ReadLineAsync(token)).ShouldBe("ready");
                Directory.CreateSymbolicLink(Path.Combine(proc, holder.Id.ToString()), "/proc/" + holder.Id);
            }
            return new(true, true);
        };
        try
        {
            var response = await sweep.SweepAsync(Request() with { Execution = new(Guid.NewGuid(), new Dictionary<Guid, Guid>()) }, ct);
            holder.ShouldNotBeNull();
            File.Exists(heldPath).ShouldBeTrue("a descriptor acquired during authorization pins this entry");
            Single(response, name).Reason.ShouldBe(TempSweepCodes.LiveProcess);
            if (tree)
                File.Exists(Path.Combine(path, "f0.bin")).ShouldBeFalse("the holder arrived after the first unlink");
        }
        finally
        {
            if (holder is not null)
            {
                if (!holder.HasExited)
                    holder.Kill();
                await holder.WaitForExitAsync(CancellationToken.None);
                holder.Dispose();
            }
        }
    }

    [Test]
    [Arguments("aged-terminal", "removed")]
    [Arguments("dry-run", "would_remove")]
    [Arguments("live-holder", "live_process")]
    [Arguments("symlink", "symlink")]
    [Arguments("wrong-parent", "outside_scope")]
    [Arguments("unfinished-owner", "owner_not_terminal")]
    [Arguments("owner-reopened", "owner_not_terminal")]
    [Arguments("receipt-too-young", "too_young")]
    [Arguments("exempt", "exempt")]
    [NativeLinuxOnly("CARD-2126 uses native Linux no-follow deletion in private fixtures")]
    public async Task Evidence_retention_checks_each_safety_boundary(string scenario, string outcome, CancellationToken ct)
    {
        using var scratch = new Scratch();
        var owner = Guid.NewGuid();
        var leaf = "task-" + owner.ToString("N")[..8];
        var root = Path.Combine(scratch.Root, "review-evidence");
        var target = Path.Combine(root, leaf);
        var outside = Path.Combine(scratch.Root, "outside", leaf);
        var actual = scenario is "symlink" or "wrong-parent" ? outside : target;
        Directory.CreateDirectory(actual);
        File.WriteAllText(Path.Combine(actual, "report.log"), "retained evidence");
        scratch.Age(actual, TimeSpan.FromHours(scenario == "receipt-too-young" ? 48 : 200));
        Directory.CreateDirectory(root);
        if (scenario == "symlink")
            Directory.CreateSymbolicLink(target, outside);
        if (scenario == "live-holder")
            scratch.Holders.Next = _ => new HolderScan(true, [new WorkspaceSlotHolder(4242, "fixture", "fd")]);

        var request = JsonSerializer.Deserialize<PhoneHomeTempSweepRequest>(JsonSerializer.Serialize(new
        {
            mode = scenario == "dry-run" ? TempSweepModes.DryRun : TempSweepModes.Execute,
            requestId = Guid.NewGuid(), minAgeHours = 24, maxEntries = 10, maxBytes = 100_000,
            evidence = new
            {
                owners = scenario == "unfinished-owner" ? Array.Empty<Guid>() : new[] { owner },
                receiptAgeHours = 168,
                exemptions = scenario == "exempt" ? new[] { target } : Array.Empty<string>(),
            },
        }), PhoneHomeFraming.Json)!;
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            _ => Uid, Uid, scratch.Clock, new TempSweepLimits(), _ => false,
            retiringRoot: Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            OwnerIsTerminal = (task, _) => Task.FromResult(task == owner && scenario != "owner-reopened"),
        };
        var response = await sweep.SweepAsync(request, ct);

        if (scenario == "wrong-parent")
            response.Candidates.ShouldNotContain(candidate => candidate.Name == leaf);
        else
        {
            var decision = Single(response, leaf);
            (decision.Reason ?? decision.Verdict).ShouldBe(outcome);
        }
        File.Exists(Path.Combine(actual, "report.log")).ShouldBe(scenario != "aged-terminal");
        response.Candidates.Count(candidate => candidate.Verdict == "removed").ShouldBe(scenario == "aged-terminal" ? 1 : 0);
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 verifies POSIX FIFO type and PID liveness")]
    public async Task Diagnostic_disposition_requires_dead_pid_and_fifo_type(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var live = $"clr-debug-pipe-{Environment.ProcessId}-1-in";
        var dead = $"clr-debug-pipe-{int.MaxValue}-1-in";
        var wrongType = $"clr-debug-pipe-{int.MaxValue}-2-in";
        Mkfifo(Path.Combine(scratch.Tmp, live), 0x180).ShouldBe(0);
        Mkfifo(Path.Combine(scratch.Tmp, dead), 0x180).ShouldBe(0);
        File.WriteAllText(Path.Combine(scratch.Tmp, wrongType), "keep");
        foreach (var name in new[] { live, dead, wrongType })
            File.SetLastWriteTimeUtc(Path.Combine(scratch.Tmp, name), Now.UtcDateTime.AddHours(-49));

        // An old file moved into temp during FIFO processing belongs to the next tick.
        var late = "c487-reg-" + Hex32() + ".txt";
        var staged = Path.Combine(scratch.Root, late);
        var arrived = Path.Combine(scratch.Tmp, late);
        File.WriteAllText(staged, "next tick");
        scratch.Age(staged, TimeSpan.FromHours(49));
        scratch.Holders.Next = _ =>
        {
            if (File.Exists(staged))
                File.Move(staged, arrived);
            return new(true, []);
        };

        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            _ => Uid, Uid, scratch.Clock, new TempSweepLimits(), _ => false,
            retiringRoot: Path.Combine(scratch.Root, "worktrees-retiring"));
        var response = await sweep.SweepAsync(
            Request() with { Evidence = new EvidenceRetentionRequest([], 168, []) }, ct);

        Single(response, live).Reason.ShouldBe(TempSweepCodes.LiveProcess);
        Single(response, dead).Verdict.ShouldBe(TempSweepCodes.Removed);
        Single(response, wrongType).Reason.ShouldBe(TempSweepCodes.UnprovenContent);
        Path.Exists(Path.Combine(scratch.Tmp, dead)).ShouldBeFalse();
        File.ReadAllText(Path.Combine(scratch.Tmp, wrongType)).ShouldBe("keep");
        response.Candidates.ShouldNotContain(candidate => candidate.Name == late);
        File.ReadAllText(arrived).ShouldBe("next tick");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NativeLinuxOnly("CARD-2126 uses Linux inode identity for a replaced file and parent")]
    public async Task Registered_file_replacement_is_kept_even_with_matching_size_and_mtime(
        bool replaceParent, CancellationToken ct)
    {
        using var scratch = new Scratch();
        var name = "c487-reg-" + Hex32() + ".txt";
        var path = Path.Combine(scratch.Tmp, name);
        var saved = Path.Combine(scratch.Root, "original");
        File.WriteAllText(path, "original");
        scratch.Age(path, TimeSpan.FromHours(49));
        var stamp = File.GetLastWriteTimeUtc(path);
        var swapped = false;
        scratch.Holders.Next = _ =>
        {
            if (!swapped)
            {
                swapped = true;
                if (replaceParent)
                {
                    Directory.Move(scratch.Tmp, saved);
                    Directory.CreateDirectory(scratch.Tmp);
                }
                else
                    File.Move(path, saved);
                File.WriteAllText(path, "survives");
                File.SetLastWriteTimeUtc(path, stamp);
            }
            return new(true, []);
        };

        var response = await scratch.Sweep().SweepAsync(Request(), ct);

        swapped.ShouldBeTrue();
        Single(response, name).Verdict.ShouldBe(TempSweepCodes.Kept);
        Single(response, name).Reason.ShouldBe(TempSweepCodes.ChangedSinceInventory);
        File.ReadAllText(path).ShouldBe("survives");
        File.ReadAllText(replaceParent ? Path.Combine(saved, name) : saved).ShouldBe("original");
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 exercises native no-follow deletion of a registered directory fixture")]
    public async Task Registered_temp_directory_with_a_nested_git_repository_is_kept(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var name = "c487-probe-" + Hex32();
        var entry = scratch.Entry(name, TimeSpan.FromHours(49));
        var git = Directory.CreateDirectory(Path.Combine(entry, "nested", ".git")).FullName;
        var head = Path.Combine(git, "HEAD");
        File.WriteAllText(head, "ref: refs/heads/local");
        scratch.Age(entry, TimeSpan.FromHours(49));

        var response = await scratch.Sweep().SweepAsync(Request(), ct);

        Single(response, name).Verdict.ShouldBe(TempSweepCodes.Kept);
        File.ReadAllText(head).ShouldBe("ref: refs/heads/local");
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 checks exact Linux evidence parent registration")]
    public async Task Adjacent_evidence_parent_is_outside_scope(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var owner = Guid.NewGuid();
        var leaf = "task-" + owner.ToString("N")[..8];
        var candidate = Directory.CreateDirectory(Path.Combine(scratch.Root, "review-evidence", leaf)).FullName;
        var adjacent = Directory.CreateDirectory(Path.Combine(scratch.Root, "review-evidence-extra", leaf)).FullName;
        foreach (var directory in new[] { candidate, adjacent })
        {
            File.WriteAllText(Path.Combine(directory, "report.log"), "fixture");
            scratch.Age(directory, TimeSpan.FromHours(200));
        }
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            _ => Uid, Uid, scratch.Clock, new TempSweepLimits(), _ => false,
            retiringRoot: Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            OwnerIsTerminal = (task, _) => Task.FromResult(task == owner),
        };

        var response = await sweep.SweepAsync(Request() with { Evidence = new([owner], 168, []) }, ct);

        Single(response, leaf).Verdict.ShouldBe(TempSweepCodes.Removed);
        Directory.Exists(candidate).ShouldBeFalse();
        File.ReadAllText(Path.Combine(adjacent, "report.log")).ShouldBe("fixture");
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 uses a private Linux process-table fixture")]
    public async Task Unreadable_process_table_entry_keeps_the_candidate(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var name = "c487-probe-" + Hex32();
        var entry = scratch.Entry(name, TimeSpan.FromHours(49));
        var proc = Directory.CreateDirectory(Path.Combine(scratch.Root, "proc")).FullName;
        var self = Directory.CreateDirectory(Path.Combine(proc, Environment.ProcessId.ToString())).FullName;
        Directory.CreateSymbolicLink(Path.Combine(self, "cwd"), scratch.Root);
        Directory.CreateDirectory(Path.Combine(self, "fd"));
        var unreadable = Directory.CreateDirectory(Path.Combine(proc, int.MaxValue.ToString())).FullName;
        Directory.CreateSymbolicLink(Path.Combine(unreadable, "cwd"), scratch.Root);
        var fd = Path.Combine(unreadable, "fd");
        var unprivileged = TempSweepNative.EffectiveUid() != 0;
        if (unprivileged)
        {
            Directory.CreateDirectory(fd);
            File.SetUnixFileMode(fd, UnixFileMode.None);
        }
        else
            File.WriteAllText(fd, "unreadable");

        try
        {
            var response = await scratch.Sweep(holders: new ProcWorkspaceSlotProcessProbe(proc)).SweepAsync(Request(), ct);
            KeptIntact(response, name, TempSweepCodes.HolderScanUnknown, entry);
        }
        finally
        {
            if (unprivileged)
                File.SetUnixFileMode(fd, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo(string path, uint mode);

    [Test]
    [NativeLinuxOnly("CARD-2126 uses the native Linux descriptor walk with a simulated mount ID")]
    public async Task Late_mount_boundary_keeps_the_entire_registered_tree(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var name = "c487-probe-" + Hex32();
        var entry = scratch.Entry(name, TimeSpan.FromHours(49), files: 1);
        var mounted = Directory.CreateDirectory(Path.Combine(entry, "mount-alias")).FullName;
        File.WriteAllText(Path.Combine(mounted, "sentinel"), "keep");
        scratch.Age(entry, TimeSpan.FromHours(49));
        var sweep = scratch.Sweep();
        var boundaryArrived = false;
        sweep.AfterDeleteInventory = _ => boundaryArrived = true;
        sweep.ReadMountId = (fd, leaf) => boundaryArrived && leaf == "mount-alias"
            ? ulong.MaxValue : TempSweepNative.MountId(fd, leaf);

        var response = await sweep.SweepAsync(Request(), ct);

        boundaryArrived.ShouldBeTrue();
        Single(response, name).Verdict.ShouldBe(TempSweepCodes.Kept);
        File.Exists(Path.Combine(entry, "f0.bin")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(mounted, "sentinel")).ShouldBe("keep");
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 checks the bounded scan over a private Linux proc table")]
    public async Task Expired_process_scan_keeps_the_registered_candidate(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var name = "c487-probe-" + Hex32();
        var entry = scratch.Entry(name, TimeSpan.FromHours(49));
        var proc = Directory.CreateDirectory(Path.Combine(scratch.Root, "proc")).FullName;
        var self = Directory.CreateDirectory(Path.Combine(proc, Environment.ProcessId.ToString())).FullName;
        Directory.CreateSymbolicLink(Path.Combine(self, "cwd"), scratch.Root);
        Directory.CreateDirectory(Path.Combine(self, "fd"));
        var probe = new ProcWorkspaceSlotProcessProbe(proc, time: new ExpiringScanClock());

        var response = await scratch.Sweep(holders: probe).SweepAsync(Request(), ct);

        KeptIntact(response, name, TempSweepCodes.HolderScanUnknown, entry);
    }

    private sealed class ExpiringScanClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _timestamp += 10;
    }
}
