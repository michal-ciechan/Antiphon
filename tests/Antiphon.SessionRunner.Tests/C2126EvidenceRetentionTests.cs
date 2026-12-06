using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2126EvidenceRetentionTests
{
    [Test]
    [Timeout(10_000)]
    [NativeLinuxOnly("CARD-2269 uses native no-follow inventory, a fixture symlink and independent flock handles")]
    public async Task Debug_evidence_sweep_removes_only_the_old_registered_unheld_task(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var root = Directory.CreateDirectory(Path.Combine(scratch.Root, "debug-evidence")).FullName;
        var leases = Directory.CreateDirectory(Path.Combine(scratch.Root, ".antiphon-debug-evidence-locks"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        var old = TimeSpan.FromDays(10);
        const string content = "fixture evidence";
        const string family = "debug-task-evidence";
        const string marker = ".antiphon-debug-evidence-owner";
        string Leaf(Guid id) => "task-" + id.ToString("N")[..8];
        string CreateEntry(string parent, string leaf, TimeSpan age, Guid? id = null)
        {
            var path = Directory.CreateDirectory(Path.Combine(parent, leaf)).FullName;
            File.WriteAllText(Path.Combine(path, "report.log"), content);
            if (id is { } owner)
            {
                var identity = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path).Identity;
                // Wire recipe for the absent producer. Bind to the managed producer when it lands.
                File.WriteAllText(Path.Combine(path, marker), JsonSerializer.Serialize(new
                {
                    version = 1, taskId = owner, identity,
                }, PhoneHomeFraming.Json));
                new FileStream(Path.Combine(leases, leaf), new FileStreamOptions
                {
                    Access = FileAccess.Write, Mode = FileMode.OpenOrCreate,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                }).Dispose();
            }
            scratch.Age(path, age);
            return path;
        }

        var eligible = Guid.Parse("22690001-0000-4000-8000-000000000001");
        var held = Guid.Parse("22690002-0000-4000-8000-000000000002");
        var young = Guid.Parse("22690003-0000-4000-8000-000000000003");
        var legacy = Guid.Parse("22690004-0000-4000-8000-000000000004");
        var linked = Guid.Parse("22690005-0000-4000-8000-000000000005");
        var unresolved = Guid.Parse("22690006-0000-4000-8000-000000000006");
        var eligiblePath = CreateEntry(root, Leaf(eligible), old, eligible);
        var heldPath = CreateEntry(root, Leaf(held), old, held);
        var youngPath = CreateEntry(root, Leaf(young), TimeSpan.FromDays(2), young);
        var legacyPath = CreateEntry(root, Leaf(legacy), old);
        var unknownPath = CreateEntry(root, "task-unrecoverable", old);
        var unresolvedPath = CreateEntry(root, Leaf(unresolved), old, unresolved);
        var adjacent = Directory.CreateDirectory(Path.Combine(scratch.Root, "debug-evidence-extra")).FullName;
        var adjacentPath = CreateEntry(adjacent, Leaf(eligible), old, eligible);
        var linkTarget = CreateEntry(scratch.Root, "link-target", old, linked);
        var linkPath = Path.Combine(root, Leaf(linked));
        Directory.CreateSymbolicLink(linkPath, linkTarget);
        var fixtureBytes = new FileInfo(Path.Combine(eligiblePath, marker)).Length
            + new FileInfo(Path.Combine(eligiblePath, "report.log")).Length;
        var owners = new[] { eligible, held, young, legacy, linked };
        var grants = owners.ToDictionary(id => id, _ => Guid.NewGuid());
        var runId = Guid.NewGuid();
        PhoneHomeTempSweepRequest DebugRequest(bool execute)
        {
            // Master ignores the additive member. Deserialize through the production wire reader.
            var evidence = JsonSerializer.SerializeToElement(new
            {
                owners = Array.Empty<Guid>(), receiptAgeHours = 168, exemptions = Array.Empty<string>(),
                debug = new { ageDays = 3, owners },
            }, PhoneHomeFraming.Json).Deserialize<EvidenceRetentionRequest>(PhoneHomeFraming.Json)!;
            return Request(execute) with
            {
                Evidence = evidence,
                Execution = execute ? new(runId, grants) : null,
            };
        }

        var journalRoot = Path.Combine(scratch.Root, "dispositions");
        var receipts = new List<TempSweepDisposition>();
        var journal = new RunnerTempSweepDispositionJournal(journalRoot, (receipt, _) =>
        {
            receipts.Add(receipt);
            return Task.CompletedTask;
        });
        var lateHold = false;
        var checks = 0;
        var leasePath = Path.Combine(leases, Leaf(eligible));
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), scratch.Clock, new TempSweepLimits(), _ => false,
            Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            OwnerIsTerminal = (id, _) => Task.FromResult(id != held && owners.Contains(id)),
            CheckExecutionAsync = (check, _) =>
            {
                if (check.Owner != eligible)
                    return Task.FromResult(new TempSweepAuthorityStatus(true, check.Owner != held));
                checks++;
                // An independently opened handle contends on the exact control inode during authority.
                using var writer = OpenFixtureLease(leasePath);
                var acquired = Flock(writer, 1 | 4);
                var error = Marshal.GetLastPInvokeError();
                acquired.ShouldBe(-1, "the sweep must already own the exclusive lease at final authority");
                error.ShouldBe(11);
                return Task.FromResult(new TempSweepAuthorityStatus(true, !lateHold));
            },
            Dispositions = journal,
        };

        var preview = await sweep.SweepAsync(DebugRequest(execute: false), ct);
        var planned = preview.Candidates.Where(row => row.Verdict == TempSweepCodes.WouldRemove).ToArray();
        planned.Length.ShouldBe(1, "the old registered Debug directory must be discovered by the dry-run allowlist");
        var candidate = planned[0];
        (candidate.Root, candidate.Name, candidate.Family).ShouldBe((root, Leaf(eligible), family));
        candidate.NewestWriteUtc.ShouldBe(Now.UtcDateTime - old);
        candidate.Bytes.ShouldBe(fixtureBytes);
        foreach (var name in new[] { Leaf(held), Leaf(young), Leaf(legacy), Leaf(linked), Leaf(unresolved), "task-unrecoverable" })
        {
            var row = Single(preview, name);
            (row.Root, row.Verdict).ShouldBe((root, TempSweepCodes.Kept));
            row.Reason.ShouldNotBeNullOrWhiteSpace();
        }
        File.ReadAllText(Path.Combine(eligiblePath, "report.log")).ShouldBe(content);

        var execute = DebugRequest(execute: true);
        using (var writer = OpenFixtureLease(leasePath))
        {
            Flock(writer, 1 | 4).ShouldBe(0);
            var busy = await sweep.SweepAsync(execute, ct);
            Single(busy, Leaf(eligible)).Verdict.ShouldBe(TempSweepCodes.Kept);
            busy.Removed.ShouldBe(0);
            File.ReadAllText(Path.Combine(eligiblePath, "report.log")).ShouldBe(content);
        }

        lateHold = true;
        var revoked = await sweep.SweepAsync(execute with { RequestId = Guid.NewGuid() }, ct);
        checks.ShouldBeGreaterThan(0, "the final authority for the matching owner was consulted");
        Single(revoked, Leaf(eligible)).Verdict.ShouldBe(TempSweepCodes.Kept);
        revoked.Removed.ShouldBe(0);
        File.ReadAllText(Path.Combine(eligiblePath, "report.log")).ShouldBe(content);
        File.Exists(Path.Combine(eligiblePath, marker)).ShouldBeTrue();

        lateHold = false;
        var batchId = Guid.NewGuid();
        var removed = await sweep.SweepAsync(execute with { RequestId = batchId }, ct);
        var deletion = removed.Candidates.Where(row => row.Verdict == TempSweepCodes.Removed).ShouldHaveSingleItem();
        (deletion.Root, deletion.Name, deletion.Bytes).ShouldBe((root, Leaf(eligible), fixtureBytes));
        (removed.Removed, removed.RemovedBytes).ShouldBe((1, fixtureBytes));
        Directory.Exists(eligiblePath).ShouldBeFalse();
        foreach (var path in new[] { heldPath, youngPath, legacyPath, adjacentPath, linkTarget, unresolvedPath, unknownPath })
            File.ReadAllText(Path.Combine(path, "report.log")).ShouldBe(content);
        new DirectoryInfo(linkPath).LinkTarget.ShouldBe(linkTarget);
        File.Exists(leasePath).ShouldBeTrue();
        await journal.ReconcileAsync(ct);
        await journal.ReconcileAsync(ct);
        var receipt = receipts.Where(record => record.Outcome == TempSweepCodes.Removed).ShouldHaveSingleItem();
        (receipt.RunId, receipt.BatchId, receipt.Path, receipt.Family, receipt.Bytes)
            .ShouldBe((runId, batchId, eligiblePath, family, fixtureBytes));
        receipt.Id.ShouldNotBe(Guid.Empty);
    }

    private static SafeFileHandle OpenFixtureLease(string path)
    {
        // O_RDWR | O_NOFOLLOW | O_CLOEXEC. Each open creates a separate Linux open-file description.
        var handle = new SafeFileHandle((IntPtr)OpenLease(path, 2 | 0x20000 | 0x80000), ownsHandle: true);
        if (!handle.IsInvalid)
            return handle;
        handle.Dispose();
        throw new IOException("Cannot open the fixture custody lease.");
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenLease(string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);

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
