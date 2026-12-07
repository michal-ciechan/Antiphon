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
    [Arguments("execute")]
    [Arguments("directory_age")]
    [Arguments("repository_root")]
    [Arguments("page")]
    [Arguments("preview")]
    [Arguments("quarantine")]
    [Arguments("controls")]
    [Arguments("registered_worktree")]
    [Arguments("unknown_ledger")]
    [Arguments("byte_page")]
    [Arguments("oversized")]
    [Arguments("active_lease")]
    [Arguments("exempt")]
    [Arguments("holder")]
    [Arguments("leaf_age")]
    [Arguments("owner_hold")]
    [Timeout(10_000)]
    [NativeLinuxOnly("CARD-2269 exercises Linux no-follow census metadata on a private evidence root")]
    public async Task Debug_evidence_census_guards(string scenario, CancellationToken ct)
    {
        DebugEvidenceCustody.Production().Root.ShouldBe(DebugEvidenceRetentionRequest.ProductionRoot);
        using var scratch = new Scratch();
        var root = Path.Combine(scratch.Root, "debug-evidence");
        var uid = TempSweepNative.EffectiveUid();
        var custody = new DebugEvidenceCustody(root, Path.Combine(scratch.Root, DebugEvidenceCustody.LockDirectoryName), uid);
        var owners = new[] { Guid.Parse("22690001-0000-4000-8000-000000000001"),
            Guid.Parse("22690002-0000-4000-8000-000000000002") };
        var age = TimeSpan.FromDays(10);
        const string contents = "census fixture";
        foreach (var owner in owners)
        {
            await custody.UseAsync(owner, create: true, (path, _, _) =>
            {
                File.WriteAllText(Path.Combine(path, "report.log"), contents);
                scratch.Age(path, age);
                return Task.CompletedTask;
            });
        }

        var firstName = DebugEvidenceCustody.Name(owners[0]);
        var first = Path.Combine(root, firstName);
        if (scenario == "directory_age")
        {
            var recent = Directory.CreateDirectory(Path.Combine(first, "recent")).FullName;
            var report = Path.Combine(recent, "old.log");
            File.WriteAllText(report, contents);
            File.SetLastWriteTimeUtc(report, Now.UtcDateTime - age);
            Directory.SetLastWriteTimeUtc(recent, Now.UtcDateTime);
            Directory.SetLastWriteTimeUtc(first, Now.UtcDateTime - age);
        }
        if (scenario == "leaf_age")
            Directory.SetLastWriteTimeUtc(first, Now.UtcDateTime);
        if (scenario == "repository_root")
            Directory.CreateDirectory(Path.Combine(root, ".git"));

        if (scenario == "page")
            File.WriteAllText(Path.Combine(root, "aaa-unregistered.log"), contents);

        using var ledger = new RunnerWorkspaceSlotLedger(Path.Combine(scratch.Root, "workspace-slots"));
        if (scenario != "unknown_ledger")
            ledger.Write(new()
            {
                QuarantinedDirectories = scenario == "quarantine"
                    ? [new() { TaskId = owners[0], Path = Path.Combine(scratch.Root, "worktrees", "ws-01"),
                        Reason = "unpublished work" }] : [],
            });

        if (scenario == "controls")
        {
            var unmarked = Directory.CreateDirectory(Path.Combine(root, "task-22690003")).FullName;
            File.WriteAllText(Path.Combine(unmarked, "old.log"), contents);
            using (custody.Acquire("task-22690003", exclusive: false, create: true)) { }
            Directory.CreateSymbolicLink(Path.Combine(root, "task-22690004"), first);
            File.CreateSymbolicLink(Path.Combine(first, "linked.log"), Path.Combine(first, "report.log"));
            File.WriteAllText(Path.Combine(root, "odd\nname"), contents);
        }

        using var registration = scenario == "registered_worktree" ? C1677RetentionScratch.Create() : null;
        RunnerWorkspaceRetention? workspaceRetention = null;
        if (registration is not null)
        {
            var linked = Path.Combine(first, "registered");
            C1677RetentionScratch.Git(registration.Repository, "worktree", "add", "--detach", linked, "HEAD");
            // Git still lists the registration even after its private checkout pointer is missing.
            File.Delete(Path.Combine(linked, ".git"));
            File.Exists(Path.Combine(linked, ".git")).ShouldBeFalse();
            workspaceRetention = new RunnerWorkspaceRetention(registration.Service(), scratch.Holders);
        }

        using var liveLease = scenario == "active_lease" ? custody.Acquire(firstName, exclusive: false) : null;
        if (scenario == "holder")
            scratch.Holders.Next = path => new HolderScan(true,
                path == first ? [new WorkspaceSlotHolder(4242, "fixture", "fd")] : []);
        var unlinks = 0;
        var journalReconciliations = 0;
        var journalMutations = 0;
        var executionChecks = 0;
        var journalRoot = Path.Combine(scratch.Root, "dispositions");
        Directory.CreateDirectory(journalRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var prior = new TempSweepDisposition(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "fixture",
            Path.Combine(scratch.Tmp, "fixture"), "fixture", 1, TempSweepCodes.Removed);
        var journalPath = Path.Combine(journalRoot, prior.Id.ToString("N") + ".json");
        var journalContents = JsonSerializer.Serialize(prior);
        File.WriteAllText(journalPath, journalContents);
        var legacy = scratch.Entry("c487-probe-" + Hex32(), age);
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            TempSweepNative.LstatUid, uid, scratch.Clock, new TempSweepLimits(), _ => false,
            Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            DebugOwner = (id, _) => Task.FromResult(scenario == "owner_hold" && id == owners[0]
                ? new RunnerRetentionOwnerStatus(id, "fixture", false, "debug_delivery_unconfirmed")
                : new RunnerRetentionOwnerStatus(id, "fixture", owners.Contains(id))),
            DebugWorktrees = workspaceRetention is null
                ? _ => Task.FromResult<IReadOnlyList<string>?>([])
                : workspaceRetention.ReadWorktreeRegistrationsAsync,
            CheckExecutionAsync = (_, _) =>
            {
                executionChecks++;
                return Task.FromResult(new TempSweepAuthorityStatus(true, true));
            },
            AfterDeleteInventory = _ => unlinks++,
            Dispositions = new RunnerTempSweepDispositionJournal(journalRoot, (_, _) =>
            {
                journalReconciliations++;
                return Task.CompletedTask;
            }, _ => journalMutations++),
        };
        var execute = scenario == "execute";
        var request = Request(execute) with
        {
            MaxEntries = scenario == "page" ? 1 : 20,
            MaxBytes = scenario == "byte_page" ? 150 : scenario == "oversized" ? 1 : 1L << 30,
            Evidence = new([], 168, scenario == "exempt" ? [Path.Combine(first, "report.log")] : [], Debug: new(3)),
            Execution = execute ? new(Guid.NewGuid(), owners.ToDictionary(id => id, _ => Guid.NewGuid())) : null,
        };

        var result = await sweep.SweepAsync(request, ct);
        (unlinks, journalReconciliations, journalMutations, executionChecks).ShouldBe((0, 0, 0, 0));
        File.ReadAllText(journalPath).ShouldBe(journalContents);
        Directory.GetFileSystemEntries(journalRoot).ShouldBe([journalPath]);
        Directory.Exists(legacy).ShouldBeTrue();
        File.ReadAllText(Path.Combine(first, "report.log")).ShouldBe(contents);
        result.Removed.ShouldBe(0);
        result.RemovedBytes.ShouldBe(0);

        switch (scenario)
        {
            case "execute":
                result.Reason.ShouldBe("execution_not_supported_in_this_version");
                result.Candidates.ShouldBeEmpty();
                break;
            case "leaf_age":
            case "directory_age":
                Single(result, firstName).Reason.ShouldBe(TempSweepCodes.TooYoung);
                break;
            case "repository_root":
                result.Candidates.Where(row => row.Verdict == TempSweepCodes.WouldRemove).ShouldBeEmpty();
                Single(result, firstName).Reason.ShouldBe("protected_repository");
                break;
            case "page":
                result.Complete.ShouldBeFalse();
                result.Truncated.ShouldBeTrue();
                result.Reason.ShouldBe("debug_page_row_limit");
                result.Candidates.ShouldHaveSingleItem().Name.ShouldBe("aaa-unregistered.log");
                var pageTwo = await sweep.SweepAsync(request with
                {
                    Evidence = request.Evidence! with { Debug = new(3, result.Continuation.ShouldNotBeNull()) },
                }, ct);
                pageTwo.Complete.ShouldBeFalse();
                pageTwo.Candidates.ShouldHaveSingleItem().Name.ShouldBe(firstName);
                var pageThree = await sweep.SweepAsync(request with
                {
                    Evidence = request.Evidence! with { Debug = new(3, pageTwo.Continuation.ShouldNotBeNull()) },
                }, ct);
                pageThree.Complete.ShouldBeTrue();
                pageThree.Continuation.ShouldBeNull();
                pageThree.Candidates.ShouldHaveSingleItem().Name.ShouldBe(DebugEvidenceCustody.Name(owners[1]));
                File.WriteAllText(Path.Combine(root, "added-after-first-page.log"), contents);
                var changed = await sweep.SweepAsync(request with
                {
                    Evidence = request.Evidence! with { Debug = new(3, result.Continuation) },
                }, ct);
                changed.Reason.ShouldBe("debug_census_changed");
                changed.Candidates.ShouldBeEmpty();
                break;
            case "preview":
                result.Complete.ShouldBeTrue();
                var positive = Single(result, firstName);
                positive.Verdict.ShouldBe(TempSweepCodes.WouldRemove);
                positive.TaskId.ShouldBe(owners[0]);
                positive.Root.ShouldBe(root);
                positive.NewestWriteUtc.ShouldBe(Now.UtcDateTime - age);
                positive.Bytes.ShouldBe(new FileInfo(Path.Combine(first, "report.log")).Length
                    + new FileInfo(Path.Combine(first, DebugEvidenceCustody.Marker)).Length);

                // The same mutation ports observe the generic temp sweep over a separate fixture.
                var legacyExecution = Request(execute: true) with { Execution = new(Guid.NewGuid(), new Dictionary<Guid, Guid>()) };
                (await sweep.SweepAsync(legacyExecution, ct)).Removed.ShouldBe(1);
                Directory.Exists(legacy).ShouldBeFalse();
                unlinks.ShouldBe(1);
                journalReconciliations.ShouldBe(1);
                journalMutations.ShouldBe(3);
                break;
            case "quarantine":
                Single(result, firstName).Reason.ShouldBe("debug_slot_quarantined");
                Single(result, DebugEvidenceCustody.Name(owners[1])).Verdict.ShouldBe(TempSweepCodes.WouldRemove);
                break;
            case "controls":
                Single(result, firstName).Verdict.ShouldBe(TempSweepCodes.Kept);
                Single(result, "task-22690003").Reason.ShouldBe("debug_marker_unproven");
                Single(result, "task-22690004").Reason.ShouldBe(TempSweepCodes.Symlink);
                Single(result, "odd%0Aname").Reason.ShouldBe("debug_name_unregistered");
                Single(result, DebugEvidenceCustody.Name(owners[1])).Verdict.ShouldBe(TempSweepCodes.WouldRemove);
                break;
            case "registered_worktree":
                Single(result, firstName).Reason.ShouldBe("protected_repository");
                break;
            case "unknown_ledger":
                Single(result, firstName).Reason.ShouldBe("debug_slot_custody_unknown");
                break;
            case "byte_page":
                result.Complete.ShouldBeFalse();
                result.Reason.ShouldBe("debug_page_byte_limit");
                result.Candidates.ShouldHaveSingleItem().Name.ShouldBe(firstName);
                var resumed = await sweep.SweepAsync(request with
                {
                    Evidence = request.Evidence! with { Debug = new(3, result.Continuation.ShouldNotBeNull()) },
                }, ct);
                resumed.Complete.ShouldBeTrue();
                resumed.Candidates.ShouldHaveSingleItem().Name.ShouldBe(DebugEvidenceCustody.Name(owners[1]));
                break;
            case "oversized":
                result.Complete.ShouldBeFalse();
                result.Reason.ShouldBe("debug_candidate_budget");
                result.Continuation.ShouldBeNull();
                result.Candidates.Count.ShouldBe(2);
                result.Candidates.ShouldAllBe(row => row.Reason == "debug_candidate_byte_limit");
                break;
            case "owner_hold":
                Single(result, firstName).Reason.ShouldBe("debug_delivery_unconfirmed");
                break;
            case "holder":
                Single(result, firstName).Reason.ShouldBe(TempSweepCodes.LiveProcess);
                break;
            case "active_lease":
                Single(result, firstName).Reason.ShouldBe("debug_lease_busy");
                break;
            case "exempt":
                Single(result, firstName).Reason.ShouldBe("exempt");
                break;
        }
    }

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

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string oldPath, string newPath);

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
