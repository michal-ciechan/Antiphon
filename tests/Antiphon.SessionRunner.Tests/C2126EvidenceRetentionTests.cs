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
    [Timeout(10_000)]
    [NativeLinuxOnly("CARD-2269 exercises Linux no-follow census metadata on a private evidence root")]
    public async Task Debug_evidence_census_guards(string scenario, CancellationToken ct)
    {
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
        if (scenario == "repository_root")
            Directory.CreateDirectory(Path.Combine(root, ".git"));

        var unlinks = 0;
        var journalWrites = 0;
        var journalRoot = Path.Combine(scratch.Root, "dispositions");
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            TempSweepNative.LstatUid, uid, scratch.Clock, new TempSweepLimits(), _ => false,
            Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            DebugOwnerIsCurrent = (id, _) => Task.FromResult(owners.Contains(id)),
            CheckExecutionAsync = (_, _) => Task.FromResult(new TempSweepAuthorityStatus(true, true)),
            BeforeDebugNativeUnlink = _ => unlinks++,
            Dispositions = new RunnerTempSweepDispositionJournal(journalRoot, (_, _) => Task.CompletedTask)
            {
                BeforeDebugCommit = _ => journalWrites++,
            },
        };
        var execute = scenario == "execute";
        var request = Request(execute) with
        {
            MaxEntries = scenario == "page" ? 1 : 20,
            Evidence = new([], 168, [], Debug: new(3, owners)),
            Execution = execute ? new(Guid.NewGuid(), owners.ToDictionary(id => id, _ => Guid.NewGuid())) : null,
        };

        var result = await sweep.SweepAsync(request, ct);
        switch (scenario)
        {
            case "execute":
                (unlinks, journalWrites, Directory.Exists(journalRoot)).ShouldBe((0, 0, false));
                File.ReadAllText(Path.Combine(first, "report.log")).ShouldBe(contents);
                result.Removed.ShouldBe(0);
                break;
            case "directory_age":
                Single(result, firstName).Reason.ShouldBe(TempSweepCodes.TooYoung);
                break;
            case "repository_root":
                result.Candidates.Where(row => row.Verdict == TempSweepCodes.WouldRemove).ShouldBeEmpty();
                break;
            case "page":
                result.Complete.ShouldBeFalse();
                result.Truncated.ShouldBeTrue();
                break;
        }
    }

    [Test]
    [Timeout(10_000)]
    [NativeLinuxOnly("CARD-2269 uses native no-follow inventory, a fixture symlink and independent flock handles")]
    public async Task Debug_evidence_sweep_removes_only_the_old_registered_unheld_task(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var root = Path.Combine(scratch.Root, "debug-evidence");
        var leases = Path.Combine(scratch.Root, DebugEvidenceCustody.LockDirectoryName);
        var uid = TempSweepNative.EffectiveUid();
        var custody = new DebugEvidenceCustody(root, leases, uid);
        var old = TimeSpan.FromDays(10);
        const string content = "fixture evidence";
        const string marker = DebugEvidenceCustody.Marker;
        const string family = DebugEvidenceRetentionRequest.Family;
        static string Leaf(Guid id) => DebugEvidenceCustody.Name(id);
        async Task<string> RegisterAsync(Guid owner, TimeSpan? age = null)
        {
            var path = Path.Combine(root, Leaf(owner));
            await custody.UseAsync(owner, create: true, (entry, _, _) =>
            {
                File.WriteAllText(Path.Combine(entry, "report.log"), content);
                scratch.Age(entry, age ?? old);
                return Task.CompletedTask;
            });
            return path;
        }

        string Unmanaged(string parent, string name)
        {
            var path = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
            File.WriteAllText(Path.Combine(path, "report.log"), content);
            scratch.Age(path, old);
            return path;
        }

        Guid Id(int index) => Guid.Parse($"2269{index:0000}-0000-4000-8000-000000000001");
        var eligible = Id(1);
        var held = Id(2);
        var young = Id(3);
        var legacy = Id(4);
        var linked = Id(5);
        var unresolved = Id(6);
        var eligiblePath = await RegisterAsync(eligible);
        var heldPath = await RegisterAsync(held);
        var youngPath = await RegisterAsync(young, TimeSpan.FromDays(2));
        var unresolvedPath = await RegisterAsync(unresolved);
        var legacyPath = Unmanaged(root, Leaf(legacy));
        using (custody.Acquire(Leaf(legacy), exclusive: false, create: true)) { }
        var unknownPath = Unmanaged(root, "task-unrecoverable");
        var adjacent = Path.Combine(scratch.Root, "debug-evidence-extra");
        var adjacentCustody = new DebugEvidenceCustody(adjacent, leases, uid);
        var adjacentPath = Path.Combine(adjacent, Leaf(eligible));
        await adjacentCustody.UseAsync(eligible, create: true, (entry, _, _) =>
        {
            File.WriteAllText(Path.Combine(entry, "report.log"), content);
            scratch.Age(entry, old);
            return Task.CompletedTask;
        });
        var linkTarget = Unmanaged(scratch.Root, "link-target");
        var linkPath = Path.Combine(root, Leaf(linked));
        Directory.CreateSymbolicLink(linkPath, linkTarget);
        var fixtureBytes = new FileInfo(Path.Combine(eligiblePath, marker)).Length
            + new FileInfo(Path.Combine(eligiblePath, "report.log")).Length;
        var owners = new HashSet<Guid> { eligible, held, young, legacy, linked };
        var runId = Guid.NewGuid();
        PhoneHomeTempSweepRequest DebugRequest(bool execute) => Request(execute) with
        {
            Evidence = new([], 168, [], Debug: new(3, owners.ToArray())),
            Execution = execute ? new(runId, owners.ToDictionary(id => id, _ => Guid.NewGuid())) : null,
        };

        var journalRoot = Path.Combine(scratch.Root, "dispositions");
        var receipts = new List<TempSweepDisposition>();
        var auditLeaseChecks = 0;
        var journal = new RunnerTempSweepDispositionJournal(journalRoot, (receipt, _) =>
        {
            receipts.Add(receipt);
            return Task.CompletedTask;
        })
        {
            BeforeDebugCommit = record =>
            {
                if (record.TaskId != eligible || record.Outcome != TempSweepCodes.Removed)
                    return;
                var handoff = new DebugEvidenceCustody(root, leases, uid);
                var busy = Should.Throw<RunnerWorkspaceNoFollowDelete.Refusal>(() =>
                    handoff.UseAsync(eligible, create: true, (_, _, _) =>
                        throw new InvalidOperationException("A writer entered during completion.")).GetAwaiter().GetResult());
                busy.Reason.ShouldBe("debug_lease_busy");
                auditLeaseChecks++;
            },
        };
        var lateHold = false;
        var checks = 0;
        var managedEntries = 0;
        var lateHolder = false;
        var lateChecks = 0;
        var foreignUid = "";
        var leasePath = Path.Combine(leases, Leaf(eligible));
        var leaseIdentity = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(leasePath).Identity;
        var sweep = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            path => path == foreignUid ? uid + 1 : TempSweepNative.LstatUid(path), uid, scratch.Clock, new TempSweepLimits(),
            _ => false, Path.Combine(scratch.Root, "worktrees-retiring"))
        {
            DebugOwnerIsCurrent = (id, _) => Task.FromResult(id != held && owners.Contains(id)),
            CheckExecutionAsync = async (check, _) =>
            {
                if (check.Owner != eligible)
                    return new(true, check.Owner != held);
                checks++;
                check.Family.ShouldBe(family);
                var blocked = await Should.ThrowAsync<RunnerWorkspaceNoFollowDelete.Refusal>(() =>
                    custody.UseAsync(eligible, create: true, (_, _, _) =>
                    {
                        managedEntries++;
                        return Task.CompletedTask;
                    }));
                blocked.Reason.ShouldBe("debug_lease_busy");
                if (lateHolder && ++lateChecks == 2)
                    scratch.Holders.Next = path => new HolderScan(true, path == eligiblePath ? [new WorkspaceSlotHolder(4242, "fixture", "fd")] : []);
                return new(true, !lateHold);
            },
            Dispositions = journal,
        };

        var preview = await sweep.SweepAsync(DebugRequest(execute: false), ct);
        var candidate = preview.Candidates.Where(row => row.Verdict == TempSweepCodes.WouldRemove).ShouldHaveSingleItem();
        (candidate.Root, candidate.Name, candidate.Family, candidate.TaskId).ShouldBe((root, Leaf(eligible), family, (Guid?)eligible));
        candidate.NewestWriteUtc.ShouldBe(Now.UtcDateTime - old);
        candidate.Bytes.ShouldBe(fixtureBytes);
        Single(preview, Leaf(held)).Reason.ShouldBe("owner_not_terminal");
        Single(preview, Leaf(young)).Reason.ShouldBe(TempSweepCodes.TooYoung);
        Single(preview, Leaf(legacy)).Reason.ShouldBe("debug_marker_unproven");
        Single(preview, Leaf(linked)).Reason.ShouldBe(TempSweepCodes.Symlink);
        Single(preview, Leaf(unresolved)).Reason.ShouldBe("owner_not_terminal");
        Single(preview, "task-unrecoverable").Reason.ShouldBe("debug_name_unregistered");
        File.ReadAllText(Path.Combine(eligiblePath, "report.log")).ShouldBe(content);

        var execute = DebugRequest(execute: true);
        var writerRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? writer = null;
        sweep.BeforeDebugLease = path =>
        {
            if (path == eligiblePath)
                writer = custody.UseAsync(eligible, create: false, async (_, _, _) => await writerRelease.Task.WaitAsync(ct));
        };
        try
        {
            var busy = await sweep.SweepAsync(execute, ct);
            Single(busy, Leaf(eligible)).Reason.ShouldBe("debug_lease_busy");
            busy.Removed.ShouldBe(0);
            File.ReadAllText(Path.Combine(eligiblePath, "report.log")).ShouldBe(content);
        }
        finally
        {
            writerRelease.TrySetResult();
            if (writer is not null)
                await writer;
            sweep.BeforeDebugLease = null;
        }

        lateHold = true;
        var revoked = await sweep.SweepAsync(execute with { RequestId = Guid.NewGuid() }, ct);
        checks.ShouldBeGreaterThan(0);
        Single(revoked, Leaf(eligible)).Reason.ShouldBe("owner_not_terminal");
        revoked.Removed.ShouldBe(0);
        File.Exists(Path.Combine(eligiblePath, marker)).ShouldBeTrue();
        lateHold = false;

        var badAlias = Path.Combine(scratch.Root, "alias");
        Directory.CreateSymbolicLink(badAlias, scratch.Root);
        sweep.DebugCustody = new DebugEvidenceCustody(Path.Combine(badAlias, "debug-evidence"), leases, uid);
        var alias = await sweep.SweepAsync(execute, ct);
        Single(alias, ".").Reason.ShouldBe("debug_root_unproven");
        alias.Removed.ShouldBe(0);
        sweep.DebugCustody = custody;

        var noPolicy = await sweep.SweepAsync(execute with { Evidence = execute.Evidence! with { Debug = null } }, ct);
        noPolicy.Candidates.ShouldNotContain(row => row.Family == family);
        var tooSmall = await sweep.SweepAsync(execute with { MaxBytes = fixtureBytes - 1 }, ct);
        Single(tooSmall, Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.TickBound);
        var stricter = await sweep.SweepAsync(execute with
        {
            MinAgeHours = 241, Evidence = execute.Evidence! with { Emergency = true },
        }, ct);
        Single(stricter, Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.TooYoung);
        var journalMissing = sweep.Dispositions;
        sweep.Dispositions = null;
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("debug_authority_unavailable");
        sweep.Dispositions = journalMissing;
        var authorityMissing = sweep.CheckExecutionAsync;
        sweep.CheckExecutionAsync = null;
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("debug_authority_unavailable");
        sweep.CheckExecutionAsync = authorityMissing;

        var exempt = await sweep.SweepAsync(execute with
        {
            Evidence = execute.Evidence! with { Exemptions = [Path.Combine(eligiblePath, "report.log")] },
        }, ct);
        Single(exempt, Leaf(eligible)).Reason.ShouldBe("exempt");
        foreignUid = Path.Combine(eligiblePath, "report.log");
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.ForeignOwner);
        foreignUid = "";
        sweep.ReadMountId = (fd, name) => name == "report.log" ? ulong.MaxValue : TempSweepNative.MountId(fd, name);
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("mount_boundary");
        sweep.ReadMountId = TempSweepNative.MountId;

        var replacement = eligiblePath + "-previous";
        sweep.BeforeDebugLease = path =>
        {
            if (path == eligiblePath)
            {
                Directory.Move(path, replacement);
                Unmanaged(root, Leaf(eligible));
            }
        };
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.ChangedSinceInventory);
        sweep.BeforeDebugLease = null;
        File.Copy(Path.Combine(replacement, marker), Path.Combine(eligiblePath, marker));
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("debug_marker_unproven");
        Directory.Move(eligiblePath, Path.Combine(scratch.Root, "replacement"));
        Directory.Move(replacement, eligiblePath);

        var protect = Path.Combine(eligiblePath, ".git");
        File.WriteAllText(protect, "gitdir: fixture");
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("protected_repository");
        File.ReadAllText(protect).ShouldBe("gitdir: fixture");
        File.Delete(protect);
        var nestedLink = Path.Combine(eligiblePath, "nested-link");
        File.CreateSymbolicLink(nestedLink, Path.Combine(linkTarget, "report.log"));
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.UnprovenContent);
        File.Delete(nestedLink);

        var markerPath = Path.Combine(eligiblePath, marker);
        var backupMarker = Path.Combine(scratch.Root, "backup-marker");
        Link(markerPath, backupMarker).ShouldBe(0);
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("debug_marker_unproven");
        File.Delete(backupMarker);
        var registeredMarker = await File.ReadAllTextAsync(markerPath, ct);
        var identity = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(eligiblePath).Identity;
        foreach (var malformed in new[]
        {
            JsonSerializer.Serialize(new { version = 2, taskId = eligible, identity }),
            JsonSerializer.Serialize(new { version = 1, taskId = Guid.Empty, identity }),
            JsonSerializer.Serialize(new { version = 1, taskId = held, identity }),
            new string('x', 513),
        })
        {
            await File.WriteAllTextAsync(markerPath, malformed, ct);
            Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("debug_marker_unproven");
        }
        await File.WriteAllTextAsync(markerPath, registeredMarker, ct);
        var heldLeaseIdentity = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(leasePath).Identity;
        var movedLease = Path.Combine(scratch.Root, "saved-lease");
        File.Move(leasePath, movedLease);
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe("debug_lease_unproven");
        File.Move(movedLease, leasePath);
        heldLeaseIdentity.ShouldBe(leaseIdentity);

        File.SetLastWriteTimeUtc(markerPath, Now.UtcDateTime.AddDays(-2));
        Single(await sweep.SweepAsync(execute, ct), Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.TooYoung);
        scratch.Age(eligiblePath, TimeSpan.FromDays(3));
        Single(await sweep.SweepAsync(DebugRequest(false), ct), Leaf(eligible)).Verdict.ShouldBe(TempSweepCodes.WouldRemove);
        scratch.Age(eligiblePath, old);

        lateHolder = true;
        var late = await sweep.SweepAsync(execute, ct);
        Single(late, Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.LiveProcess);
        late.Removed.ShouldBe(0);
        lateHolder = false;
        scratch.Holders.Next = _ => new HolderScan(true, []);

        Unmanaged(root, "aaa-unregistered");
        Unmanaged(root, "aab-unregistered");
        var limited = new RunnerTempSweep(scratch.Tmp, RunnerTempSweep.RegisteredFamilies, scratch.Holders,
            TempSweepNative.LstatUid, uid, scratch.Clock, new TempSweepLimits { MaxReportedKept = 1 },
            _ => false, Path.Combine(scratch.Root, "worktrees-retiring")) { DebugOwnerIsCurrent = sweep.DebugOwnerIsCurrent };
        var bounded = await limited.SweepAsync(DebugRequest(false), ct);
        bounded.Truncated.ShouldBeTrue();
        bounded.Candidates.ShouldHaveSingleItem().Reason.ShouldBe("debug_name_unregistered");

        var reserved = Unmanaged(scratch.Root, "reserved-generation");
        var faulty = Id(7);
        var faultyPath = await RegisterAsync(faulty);
        owners.Add(faulty);
        var attempts = 0;
        var batchId = Guid.NewGuid();
        sweep.BeforeDebugNativeUnlink = path =>
        {
            if (!path.StartsWith(faultyPath + "/", StringComparison.Ordinal))
                return;
            attempts++;
            var intent = Directory.EnumerateFiles(journalRoot, "*.json")
                .Select(file => JsonSerializer.Deserialize<TempSweepDisposition>(File.ReadAllText(file))!)
                .Single(record => record.Path == faultyPath);
            (intent.Outcome, intent.Bytes, intent.TaskId).ShouldBe(("intent", 0L, (Guid?)faulty));
            throw new IOException("Fixture refused the native unlink.");
        };
        var removed = await sweep.SweepAsync(DebugRequest(true) with { RequestId = batchId }, ct);
        var deletion = removed.Candidates.Where(row => row.Verdict == TempSweepCodes.Removed).ShouldHaveSingleItem();
        (deletion.Root, deletion.Name, deletion.Bytes).ShouldBe((root, Leaf(eligible), fixtureBytes));
        (removed.Removed, removed.RemovedBytes).ShouldBe((1, fixtureBytes));
        Directory.Exists(eligiblePath).ShouldBeFalse();
        Single(removed, Leaf(faulty)).Reason.ShouldBe(TempSweepCodes.DeleteFailed);
        attempts.ShouldBe(1);
        foreach (var path in new[] { heldPath, youngPath, legacyPath, adjacentPath, linkTarget, unresolvedPath, unknownPath, faultyPath })
            File.ReadAllText(Path.Combine(path, "report.log")).ShouldBe(content);
        new DirectoryInfo(linkPath).LinkTarget.ShouldBe(linkTarget);
        managedEntries.ShouldBe(0);
        var restartedJournal = new RunnerTempSweepDispositionJournal(journalRoot, (record, _) =>
        {
            receipts.Add(record);
            return Task.CompletedTask;
        });
        await restartedJournal.ReconcileAsync(ct);
        await restartedJournal.ReconcileAsync(ct);
        attempts.ShouldBe(1);
        var receipt = receipts.Where(record => record.Outcome == TempSweepCodes.Removed).ShouldHaveSingleItem();
        (receipt.RunId, receipt.BatchId, receipt.Path, receipt.Family, receipt.Bytes, receipt.TaskId)
            .ShouldBe((runId, batchId, eligiblePath, family, fixtureBytes, (Guid?)eligible));
        deletion.DispositionId.ShouldBe(receipt.Id);
        var interrupted = receipts.Single(record => record.TaskId == faulty);
        (interrupted.Outcome, interrupted.Bytes).ShouldBe(("interrupted", 0L));
        Single(removed, Leaf(faulty)).DispositionId.ShouldBe(interrupted.Id);
        auditLeaseChecks.ShouldBe(1);
        Directory.Move(reserved, eligiblePath);
        await File.WriteAllTextAsync(markerPath, registeredMarker, ct);
        var generationDenied = await Should.ThrowAsync<RunnerWorkspaceNoFollowDelete.Refusal>(() =>
            custody.UseAsync(eligible, create: false, (_, _, _) =>
                throw new InvalidOperationException("An old generation was admitted.")));
        generationDenied.Reason.ShouldBe("debug_marker_unproven");
        Directory.Move(eligiblePath, reserved);
        await RegisterAsync(eligible);
        RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(leasePath).Identity.ShouldBe(leaseIdentity);

        var oneEntry = await sweep.SweepAsync(DebugRequest(false) with { MaxEntries = 1 }, ct);
        oneEntry.Removed.ShouldBe(1);
        oneEntry.Truncated.ShouldBeTrue();
        File.Exists(Path.Combine(faultyPath, "report.log")).ShouldBeTrue();

        sweep.BeforeDebugLease = path =>
        {
            if (path == eligiblePath)
                scratch.Clock.Advance(TimeSpan.FromMinutes(5));
        };
        var expired = await sweep.SweepAsync(DebugRequest(true), ct);
        Single(expired, Leaf(eligible)).Reason.ShouldBe(TempSweepCodes.TickBound);
        expired.Truncated.ShouldBeTrue();
        expired.Removed.ShouldBe(0);
        File.Exists(Path.Combine(eligiblePath, "report.log")).ShouldBeTrue();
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
