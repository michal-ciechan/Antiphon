using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryMutationLeaseTests
{
    private sealed record LegacyMarker(int Schema, Guid Id, string Common, int ProcessId, long StartTicks,
        RepositoryVerificationIdentity Identity);

    private static RepositoryVerificationIdentity Identity(ScratchGitRepo repo) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), new string('a', 40),
            repo.WorktreeRoot, repo.Path, "refs/heads/source", "refs/heads/master");

    [Test]
    public async Task C668_RepairUpgradeAdmitsLegacyMarkerNamingThisServer()
    {
        using var repo = new ScratchGitRepo("c668-upgrade");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var directory = Directory.CreateDirectory(Path.Combine(common, "antiphon"));
        using var server = Process.GetCurrentProcess();
        var marker = new LegacyMarker(1, Guid.NewGuid(), common, server.Id,
            server.StartTime.ToUniversalTime().Ticks - 1, Identity(repo));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "verification-window.json"), JsonSerializer.Serialize(marker));
        await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        lease.ShouldNotBeNull("a previous coordinator had this PID before the upgrade");
    }

    [Test]
    public async Task C668_RepairRollbackMarkerKeepsLegacyUtcTicks()
    {
        using var repo = new ScratchGitRepo("c668-rollback");
        var git = new LandingGit();
        var leases = new RepositoryMutationLease(git);
        await using var execution = await new LandExecutionLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        await using var mutation = await leases.TryAcquireAsync(repo.Path, CancellationToken.None);
        var identity = Identity(repo);
        await using var window = await leases.OpenVerificationWindowAsync(mutation.ShouldNotBeNull(),
            execution.ShouldNotBeNull(), identity, CancellationToken.None);
        var common = mutation.CommonDirectory;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(common, "antiphon", "verification-window.json"));
        var legacy = JsonSerializer.Deserialize<LegacyMarker>(bytes).ShouldNotBeNull();
        legacy.StartTicks.ShouldBeInRange(DateTime.UnixEpoch.Ticks, DateTime.UtcNow.Ticks);
        legacy.ShouldBe(new LegacyMarker(1, window.ShouldNotBeNull().Id, common, Environment.ProcessId, legacy.StartTicks, identity));
        if (OperatingSystem.IsLinux())
            JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("KernelIdentity").GetString()
                .ShouldBe(RepositoryRecoveryCommand.KernelIdentity(Environment.ProcessId));
    }

    [Test]
    public async Task C668_RepairForeignNamespaceMarkerCannotAdmitAnAbsentPid()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var repo = new ScratchGitRepo("c668-namespace");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var directory = Directory.CreateDirectory(Path.Combine(common, "antiphon"));
        var marker = new
        {
            Schema = 1, Id = Guid.NewGuid(), Common = common, ProcessId = int.MaxValue,
            StartTicks = DateTime.UtcNow.Ticks, Identity = Identity(repo),
            KernelIdentity = RepositoryRecoveryCommand.KernelIdentity(Environment.ProcessId, "pid:[1]")
        };
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "verification-window.json"), JsonSerializer.Serialize(marker));
        await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        lease.ShouldBeNull("the coordinator is not visible from this PID namespace");
    }

    [Test]
    public async Task C668_RepairOwnedCleanFencesBeforePublishingDatabaseIdentity()
    {
        using var repo = new ScratchGitRepo("c668-clean");
        var git = new LandingGit();
        // LandWorkspace runs clean through the landing row's started callback. Check the
        // durable intent at the launch boundary even if git exits before we can read its PID.
        var fenced = false;
        using var gate = LandingGit.GateDestructiveStep(async ct =>
        {
            await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, ct);
            fenced = lease is null;
            return null;
        });
        var result = await git.RunOwnedAsync(repo.Path, ["clean", "-fdx"], (_, _, _) => Task.CompletedTask, CancellationToken.None);
        result.Succeeded.ShouldBeTrue();
        fenced.ShouldBeTrue("an older server compares a tagged database identity unequal, so the journal must fence");
        await using var after = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        after.ShouldNotBeNull();
    }

    [Test]
    [Arguments("malformed")]
    [Arguments("torn-start")]
    [Arguments("directory-replaced-by-file")]
    public async Task C448_C24_UnreadableJournalStateCannotAdmitAWriter(string variant)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
        var directory = Path.Combine(common, "antiphon", "children");
        Directory.CreateDirectory(directory);
        if (variant == "directory-replaced-by-file")
        {
            Directory.Delete(directory); // Fixture-owned, confirmed empty.
            await File.WriteAllTextAsync(directory, "unknown bytes");
        }
        else await File.WriteAllTextAsync(Path.Combine(directory, variant == "torn-start" ? "child.json.tmp" : "child.json"), "unknown bytes");
        var leases = new RepositoryMutationLease(fixture.Git);
        await using var held = await leases.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        held.ShouldBeNull("unknown or unreadable standing child evidence must hold repository admission");
        await fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C448_V28_CancellationAwaitsOwnedGitBeforeReleasingExclusion()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var hooks = Path.Combine(fixture.Root, "cancel-hooks");
        Directory.CreateDirectory(hooks);
        await File.WriteAllTextAsync(Path.Combine(hooks, "pre-commit"), "#!/bin/sh\nmkdir -p .antiphon\nprintf ready > .antiphon/owned-hook.ready\nsleep 90\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(hooks, "pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await fixture.RequiredAsync(fixture.Repository, "config", "core.hooksPath", hooks);
        await fixture.RequiredAsync(fixture.Repository, "config", "user.name", "Fixture");
        await fixture.RequiredAsync(fixture.Repository, "config", "user.email", "fixture@example.invalid");
        var provider = new RepositoryMutationLease(fixture.Git);
        await using var lease = await provider.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        lease.ShouldNotBeNull();
        using var unrelated = StartSleeper();
        using var cancellation = new CancellationTokenSource();
        Process? child = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Hang task d268c50c: the real LandingGit, with its git child marked so the check below
        // sees a hook descendant the cancellation leaves running.
        using var leaks = DescendantLeakScope.Create();
        var mutation = new ScopedLandingGit(leaks).RunOwnedAsync(fixture.Source, ["commit", "--allow-empty", "-m", "owned cancel"],
            (pid, ticks, _) =>
            {
                child = Process.GetProcessById(pid);
                RepositoryRecoveryCommand.StartTicks(child.Id).ShouldBe(ticks);
                started.SetResult();
                return Task.CompletedTask;
            }, cancellation.Token);
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await started.Task.WaitAsync(budget.Token);
            var marker = Path.Combine(fixture.Source, ".antiphon", "owned-hook.ready");
            while (!File.Exists(marker))
            {
                if (mutation.IsCompleted) await mutation;
                await Task.Delay(50, budget.Token);
            }
            child!.HasExited.ShouldBeFalse();
            await using (var contender = await provider.TryAcquireAsync(fixture.Source, CancellationToken.None))
                contender.ShouldBeNull();
            cancellation.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(async () => await mutation);
            child.HasExited.ShouldBeTrue("cancellation must await the exact owned process before returning");
            unrelated.HasExited.ShouldBeFalse();
            provider.Owns(lease, lease.CommonDirectory).ShouldBeTrue();
            // Cancellation can hand pipe draining to the EOF continuation. Keep the lease
            // until the same standing-journal evidence used by admission confirms cleanup.
            // Loaded Linux p95 was 1.61s (30 cases); round twice that up to four seconds.
            var cleanup = Stopwatch.StartNew();
            while (await RepositoryChildJournal.HasUnfinishedAsync(lease.CommonDirectory, fixture.Git, CancellationToken.None)
                   && cleanup.Elapsed < TimeSpan.FromSeconds(4))
                await Task.Delay(50);
            Console.WriteLine($"C448_CANCEL journalCleanupSeconds={cleanup.Elapsed.TotalSeconds:F3}");
            Directory.EnumerateFiles(Path.Combine(lease.CommonDirectory, "antiphon", "children")).ShouldBeEmpty();
            await lease.DisposeAsync();
            await using var admitted = await provider.TryAcquireAsync(fixture.Source, CancellationToken.None);
            admitted.ShouldNotBeNull();
            File.Exists(Path.Combine(lease.CommonDirectory, "antiphon", "landing.lock")).ShouldBeTrue();
            await fixture.AssertRemoteSourceAsync();
        }
        finally
        {
            cancellation.Cancel();
            try { try { await mutation; } catch (OperationCanceledException) { } }
            finally
            {
                child?.Dispose();
                if (!unrelated.HasExited) unrelated.Kill(true);
                await unrelated.WaitForExitAsync();
            }
        }
        await leaks.AssertNoneAliveAsync(TimeSpan.FromSeconds(5),
            "cancellation must not leave the hook's sleep running (run ae84478d antiphon all-group-118 completed-but-hung)");
    }

    /// <summary>The production LandingGit, with every git child it starts in a test leak scope.</summary>
    private sealed class ScopedLandingGit(DescendantLeakScope leaks) : LandingGit
    {
        protected override void ConfigureProcess(ProcessStartInfo start) => leaks.Apply(start);

        protected override Process? StartProcess(ProcessStartInfo start)
        {
            var process = base.StartProcess(start);
            if (process is not null) leaks.Adopt(process);
            return process;
        }
    }

    [Test]
    [Arguments("exited")]
    [Arguments("streams-closed")]
    [Arguments("not-started")]
    [Arguments("exited-async")]
    public async Task C448_JournalRemovalRetriesTransientDeleteFailuresBeforeRelease(string completion)
    {
        using var repo = new ScratchGitRepo("c448-delete-retry");
        var provider = new RepositoryMutationLease(new LandingGit());
        await using var lease = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
        lease.ShouldNotBeNull();
        var attempts = 0;
        var journal = await RepositoryChildJournal.BeginAsync(repo.Path, null, path =>
        {
            provider.Owns(lease, lease.CommonDirectory).ShouldBeTrue("every delete attempt precedes exclusion release");
            if (++attempts <= 2) throw new IOException("fixture sharing violation");
            File.Delete(path);
        }, CancellationToken.None);
        using var child = await ExitedJournalChildAsync(journal, completion);

        await Should.NotThrowAsync(() => CompleteJournalAsync(journal, child, completion));

        attempts.ShouldBe(3, "two transient failures must be retried before completion returns");
        (await RepositoryChildJournal.HasUnfinishedAsync(lease.CommonDirectory, new LandingGit(), CancellationToken.None)).ShouldBeFalse();
        Directory.EnumerateFiles(Path.Combine(lease.CommonDirectory, "antiphon", "children")).ShouldBeEmpty();
        await lease.DisposeAsync();
        await using var admitted = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
        admitted.ShouldNotBeNull();
    }

    [Test]
    [Arguments("exited")]
    [Arguments("streams-closed")]
    [Arguments("not-started")]
    [Arguments("exited-async")]
    public async Task C448_JournalRemovalFailureKeepsFenceAndRecordsReason(string completion)
    {
        using var repo = new ScratchGitRepo("c448-delete-failure");
        var provider = new RepositoryMutationLease(new LandingGit());
        await using var lease = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
        lease.ShouldNotBeNull();
        var attempts = 0;
        var journal = await RepositoryChildJournal.BeginAsync(repo.Path, null, _ =>
        {
            provider.Owns(lease, lease.CommonDirectory).ShouldBeTrue();
            attempts++;
            throw new IOException("fixture permanent sharing violation");
        }, CancellationToken.None);
        using var child = await ExitedJournalChildAsync(journal, completion);
        var watch = Stopwatch.StartNew();

        var failure = await Should.ThrowAsync<IOException>(() => CompleteJournalAsync(journal, child, completion));

        failure.Message.ShouldContain("repository_child_journal_cleanup_failed");
        attempts.ShouldBeGreaterThan(1);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "cleanup retries have a finite two-second allowance");
        provider.Owns(lease, lease.CommonDirectory).ShouldBeTrue();
        var path = Directory.EnumerateFiles(Path.Combine(lease.CommonDirectory, "antiphon", "children")).ShouldHaveSingleItem();
        using var record = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        record.RootElement.GetProperty("CleanupFailure").GetString().ShouldBe("delete_failed");
        await lease.DisposeAsync();
        await using var fenced = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
        fenced.ShouldBeNull("releasing the OS handle must not admit a writer across failed cleanup");
        (await provider.DescribeUnavailableAsync(repo.Path, CancellationToken.None)).ShouldContain("scripts/antiphon recover-repository-children");
    }

    // Group 111 (run aa64a906): a reader holding the journal on Windows denied StartedAsync's replace.
    [Test]
    [Arguments("access-denied")]
    [Arguments("sharing-violation")]
    public async Task C1076_JournalReplaceRetriesTransientReaderDenialBeforeStartReturns(string denial)
    {
        using var repo = new ScratchGitRepo("c1076-replace-retry");
        var deny = false;
        var attempts = 0;
        var journal = await RepositoryChildJournal.BeginAsync(repo.Path, null, File.Delete, (source, destination) =>
        {
            if (deny && ++attempts <= 2)
                throw denial == "access-denied"
                    ? new UnauthorizedAccessException("fixture reader holds the journal")
                    : new IOException("fixture sharing violation");
            File.Move(source, destination, true);
        }, CancellationToken.None);
        var common = await new LandingGit().CommonDirectoryAsync(repo.Path, CancellationToken.None);
        deny = true;

        await Should.NotThrowAsync(() => journal.StartedAsync(Environment.ProcessId, new ProcessStartIdentity(42), CancellationToken.None));

        attempts.ShouldBe(3, "two transient reader denials must be retried before the start record returns");
        var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).ShouldHaveSingleItem();
        var record = System.Text.Json.JsonSerializer.Deserialize<RepositoryChildJournal.ChildRecord>(File.ReadAllBytes(path))!;
        record.ProcessId.ShouldBe(Environment.ProcessId);
        record.StartTicks.ShouldBe(42L);
        Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children-staging")).ShouldBeEmpty();
        journal.NotStarted();
    }

    [Test]
    public async Task C1076_JournalReplaceFailureKeepsPriorRecordAndFailsLoudly()
    {
        using var repo = new ScratchGitRepo("c1076-replace-failure");
        var deny = false;
        var attempts = 0;
        var journal = await RepositoryChildJournal.BeginAsync(repo.Path, null, File.Delete, (source, destination) =>
        {
            if (deny)
            {
                attempts++;
                throw new UnauthorizedAccessException("fixture reader never releases the journal");
            }
            File.Move(source, destination, true);
        }, CancellationToken.None);
        var common = await new LandingGit().CommonDirectoryAsync(repo.Path, CancellationToken.None);
        deny = true;
        var watch = Stopwatch.StartNew();

        var failure = await Should.ThrowAsync<IOException>(() => journal.StartedAsync(Environment.ProcessId, new ProcessStartIdentity(42), CancellationToken.None));

        failure.Message.ShouldContain("repository_child_journal_save_failed");
        failure.InnerException.ShouldBeOfType<UnauthorizedAccessException>();
        attempts.ShouldBeGreaterThan(1);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "replace retries have a finite two-second allowance");
        var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).ShouldHaveSingleItem();
        var record = System.Text.Json.JsonSerializer.Deserialize<RepositoryChildJournal.ChildRecord>(File.ReadAllBytes(path))!;
        record.ProcessId.ShouldBeNull("the prior durable start-intent record stays the fence");
        Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children-staging")).ShouldBeEmpty();
        (await RepositoryChildJournal.HasUnfinishedAsync(common, new LandingGit(), CancellationToken.None)).ShouldBeTrue();
        File.Delete(path);
    }

    private static async Task<Process?> ExitedJournalChildAsync(RepositoryChildJournal journal, string completion)
    {
        if (completion == "not-started") return null;
        var child = StartSleeper();
        try { await journal.StartedAsync(child, CancellationToken.None); }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync();
        }
        return child;
    }

    private static Task CompleteJournalAsync(RepositoryChildJournal journal, Process? child, string completion)
    {
        switch (completion)
        {
            case "exited": journal.Exited(child!); break;
            case "streams-closed": journal.StreamsClosed(); break;
            case "not-started": journal.NotStarted(); break;
            case "exited-async": return journal.ExitedAsync(CancellationToken.None);
            default: throw new ArgumentOutOfRangeException(nameof(completion));
        }
        return Task.CompletedTask;
    }
    private static Process StartSleeper()
    {
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 90" }) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    [Test]
    [Arguments("alive")]
    [Arguments("reused")]
    [Arguments("unknown")]
    [Arguments("exited")]
    public async Task C448_C24_StandingJournalFencesAdmissionByStartIdentity(string state)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var provider = new RepositoryMutationLease(fixture.Git);
        var journal = await RepositoryChildJournal.BeginAsync(fixture.Repository, CancellationToken.None);
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 90" }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        try
        {
            if (state != "unknown")
                await journal.StartedAsync(child.Id, RepositoryRecoveryCommand.StartIdentity(child, state == "reused"), CancellationToken.None);
            if (state == "exited") { child.Kill(true); await child.WaitForExitAsync(); }
            await using var admitted = await provider.TryAcquireAsync(fixture.Source, CancellationToken.None);
            admitted.ShouldBeNull("unacknowledged root exit or reused PID cannot prove descendant exit");
            if (state != "exited") child.HasExited.ShouldBeFalse("admission never kills a recorded or reused PID");
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync();
            journal.Exited(child);
        }
        await using var after = await provider.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        after.ShouldNotBeNull();
    }

    // CARD-0661. A git child that exits before the journal reads its start identity. On Linux the
    // exited child is reaped and Process.StartTime throws; Windows still reads it through the
    // handle. Either way the command must not fail, the record must name the child, and the file
    // must keep fencing admission until its owner acknowledges the exit.
    [Test]
    public async Task C661_AlreadyExitedChildIsJournalledInsteadOfThrowing()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var provider = new RepositoryMutationLease(fixture.Git);
        var journal = await RepositoryChildJournal.BeginAsync(fixture.Repository, CancellationToken.None);
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("--version");
        using var child = Process.Start(start)!;
        await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync(); // Exited, and on Linux reaped, before its identity is read.

        await journal.StartedAsync(child, CancellationToken.None);

        var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
        var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
        var record = (await RepositoryChildJournalReader.ReadAsync(path))!;
        record.ProcessId.ShouldBe(child.Id);
        (record.Completed || record.StartTicks is not null)
            .ShouldBeTrue("the child is identified by its start identity or recorded as completed");
        await using (var fenced = await provider.TryAcquireAsync(fixture.Source, CancellationToken.None))
            fenced.ShouldBeNull("the journal fences admission until its owner acknowledges the exit");
        journal.Exited(child);
        File.Exists(path).ShouldBeFalse();
        await using var after = await provider.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        after.ShouldNotBeNull();
    }

    // CARD-0661 (review c09b17c8 #2). A real mutating Git child exits before RunOwnedAsync reads its
    // start identity, which the platform can no longer report (Linux after reaping; the seam makes
    // that deterministic on Windows, which still reads it through the handle). The command succeeds
    // and the started callback is skipped, so the caller's persisted child state stays unknown:
    // after a crash here landing recovery refuses with interrupted_process_requires_inspection
    // rather than trusting a fabricated identity. The owner still clears its own journal on return.
    [Test]
    public async Task C661_FastExitingOwnedChildLeavesTheCallersChildStateUnknown()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var git = new IdentityLostGit(Path.Combine(fixture.Root, "home"), fixture.TaskId);
        // The caller's shape (AgentTaskLandingProtocol.OwnedAsync): persist intent with no identity,
        // let the callback persist the identity, clear only after the command returns.
        var op = new Antiphon.Server.Domain.Entities.AgentTaskLanding { TaskId = fixture.TaskId, ChildOperation = "commit" };
        var saves = new List<(string? Operation, int? ProcessId, long? StartTicks)>();
        void Save() => saves.Add((op.ChildOperation, op.ChildProcessId, op.ChildProcessStartTicks));
        Save();

        var result = await git.RunOwnedAsync(fixture.Source, ["commit", "--allow-empty", "-m", "fast exit"],
            (pid, ticks, _) =>
            {
                op.ChildProcessId = pid;
                op.ChildProcessStartTicks = ticks;
                Save();
                return Task.CompletedTask;
            }, CancellationToken.None);

        result.Succeeded.ShouldBeTrue("a child that exited before its identity was read must not fail the command");
        git.Reads.ShouldBe(1, "one identity read serves the journal and the caller");
        git.ExitedAtRead.ShouldBeTrue("the seam only reports a genuinely exited child as unidentifiable");
        saves.Count.ShouldBe(1, "the started callback is skipped for an unidentifiable child");
        op.ChildOperation.ShouldBe("commit");
        op.ChildProcessId.ShouldBeNull("the caller's persisted child state stays unknown, never a fabricated PID");
        op.ChildProcessStartTicks.ShouldBeNull("the caller's persisted child state stays unknown, never a fabricated identity");
        (await fixture.RequiredAsync(fixture.Source, "log", "-1", "--format=%s")).Trim().ShouldBe("fast exit");

        var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
        Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).ShouldBeEmpty(
            "the owner acknowledges its completed child once the streams drain");
        await using var after = await new RepositoryMutationLease(fixture.Git).TryAcquireAsync(fixture.Repository, CancellationToken.None);
        after.ShouldNotBeNull();
        await fixture.AssertRemoteSourceAsync();
    }

    // CARD-0661 (review 047193d4). The same fast exit through the real AgentTaskLandingProtocol and
    // Postgres: the owned rebase child exits before its identity is read, and the worker dies before
    // the protocol's clearing save. The persisted landing names the child operation with no identity,
    // and crash recovery refuses as needs-inspection instead of trusting or discarding that state.
    [Test]
    public async Task C661_FastExitingOwnedChildPersistsUnknownIdentityAndRecoveryRefuses()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var git = new IdentityLostGit(Path.Combine(h.Fixture.Root, "home"), h.Fixture.TaskId) { Armed = false };
        git.BeforeCommand = (_, arguments) =>
        {
            git.Armed = arguments.Contains("rebase"); // Only the protocol's owned rebase loses its identity.
            return Task.FromResult<Antiphon.Server.Application.Dtos.LandingGitResult?>(null);
        };
        h.ConfigureServices = services => services.AddSingleton<Antiphon.Server.Application.Interfaces.ILandingGit>(git);
        await h.RestartServicesAsync();
        // The worker dies after the child exits, before the protocol clears its child state.
        h.Fault.Matches = op => git.Reads > 0 && op.ChildOperation is null;

        await Should.ThrowAsync<LandingSafetyHarness.InjectedSaveFailure>(() => h.RunAsync());

        h.Fault.Triggered.ShouldBeTrue();
        git.Reads.ShouldBe(1, "exactly the owned rebase read its identity");
        git.ExitedAtRead.ShouldBeTrue("the seam only reports a genuinely exited child as unidentifiable");
        await using (var observer = h.CreateContext())
        {
            var persisted = await observer.AgentTaskLandings.AsNoTracking()
                .SingleAsync(o => o.TaskId == h.Fixture.TaskId && o.Active);
            persisted.Phase.ShouldBe(Antiphon.Server.Domain.Enums.LandPhase.RebaseStarted);
            persisted.ChildOperation.ShouldNotBeNull().ShouldContain("rebase");
            persisted.ChildProcessId.ShouldBeNull("an unidentifiable child is never persisted with a fabricated PID");
            persisted.ChildProcessStartTicks.ShouldBeNull("an unidentifiable child is never persisted with a fabricated identity");
        }

        h.Fault.Matches = null;
        h.ConfigureServices = null;
        await h.RestartServicesAsync();
        await h.RunAsync();

        var recovered = (await h.OperationAsync()).ShouldNotBeNull();
        recovered.LastReason.ShouldBe("interrupted_process_requires_inspection");
        recovered.ChildOperation.ShouldNotBeNull("recovery keeps the unknown child for inspection");
        recovered.ChildProcessId.ShouldBeNull();
        recovered.ChildProcessStartTicks.ShouldBeNull();
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.TargetRef)).Trim()
            .ShouldBe(h.Fixture.SeedSha, "a refused recovery publishes nothing");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    private sealed class IdentityLostGit(string home, Guid taskId) : LandingGitFixture.FixtureGit(home, taskId)
    {
        public bool Armed { get; set; } = true;
        public int Reads { get; private set; }
        public bool ExitedAtRead { get; private set; }

        protected override ProcessStartIdentity? TryReadStartIdentity(Process child)
        {
            if (!Armed) return base.TryReadStartIdentity(child);
            Reads++;
            child.WaitForExit(); // A genuinely fast-exiting child: stdout is already being drained.
            ExitedAtRead = child.HasExited;
            return null;
        }
    }

    [Test]
    public async Task C448_C24_KilledWorkerLeavesLiveGitChildFenced()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var hooks = Path.Combine(fixture.Root, "hooks");
        Directory.CreateDirectory(hooks);
        await File.WriteAllTextAsync(Path.Combine(hooks, "pre-commit"), "#!/bin/sh\nsleep 90\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(hooks, "pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await fixture.RequiredAsync(fixture.Repository, "config", "core.hooksPath", hooks);
        var worker = Path.Combine(fixture.Root, "crash-worker.ps1");
        await File.WriteAllTextAsync(worker, RepositoryLeaseCrashWorker.CrashScript);
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-File", worker, typeof(LandingGit).Assembly.Location, fixture.Source })
            start.ArgumentList.Add(arg);
        // This worker uses the real LandingGit, so it does not inherit FixtureGit's process
        // overrides. Pin its identity and blocking hook instead of borrowing global Git config.
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(fixture.Root, "home", "empty-config");
        start.Environment["GIT_AUTHOR_NAME"] = "C448 Fixture";
        start.Environment["GIT_AUTHOR_EMAIL"] = "fixture@example.invalid";
        start.Environment["GIT_COMMITTER_NAME"] = "C448 Fixture";
        start.Environment["GIT_COMMITTER_EMAIL"] = "fixture@example.invalid";
        start.Environment["GIT_CONFIG_COUNT"] = "3";
        start.Environment["GIT_CONFIG_KEY_0"] = "commit.gpgSign";
        start.Environment["GIT_CONFIG_VALUE_0"] = "false";
        start.Environment["GIT_CONFIG_KEY_1"] = "credential.helper";
        start.Environment["GIT_CONFIG_VALUE_1"] = "";
        start.Environment["GIT_CONFIG_KEY_2"] = "core.hooksPath";
        start.Environment["GIT_CONFIG_VALUE_2"] = hooks;
        // Hang task d268c50c: on Windows the hook's msys sleep is the worker's descendant but not
        // in the process tree of the recorded Git child, so it is tracked from the worker down.
        using var leaks = DescendantLeakScope.Create();
        leaks.Apply(start);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Process? child = null;
        using var unrelated = StartSleeper();
        try
        {
            leaks.AdoptOrKill(process);
            var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
            var directory = Path.Combine(common, "antiphon", "children");
            RepositoryChildJournal.ChildRecord? record = null;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (record?.ProcessId is null && !process.HasExited)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (Directory.Exists(directory))
                {
                    var path = Directory.EnumerateFiles(directory, "*.json").SingleOrDefault();
                    if (path is not null) record = await RepositoryChildJournalReader.ReadAsync(path);
                }
                if (record?.ProcessId is null) await Task.Delay(50, budget.Token);
            }
            record.ShouldNotBeNull(process.HasExited ? await error : "child start must be acknowledged");
            record.ProcessId.ShouldNotBeNull(process.HasExited ? await error : "child start must be acknowledged");
            record.StartTicks.ShouldNotBeNull("the worker must record the real child's start identity");
            child = Process.GetProcessById(record.ProcessId.Value);
            child.HasExited.ShouldBeFalse("the journal identifies a live Git child");
            process.Kill(entireProcessTree: false); // Actual OS worker death, not an in-process exception.
            await process.WaitForExitAsync();
            child.HasExited.ShouldBeFalse();
            var liveSnapshot = Path.Combine(fixture.Root, "live-child-before-recovery.json");
            var recordPath = Directory.EnumerateFiles(directory, "*.json").Single();
            // CARD-0668: the original bytes must survive a second reader after worker death.
            File.Copy(recordPath, liveSnapshot);
            var recorded = (await RepositoryChildJournalReader.ReadAsync(recordPath)).ShouldNotBeNull();
            recorded.ProcessId.ShouldBe(child.Id);
            recorded.StartTicks.ShouldNotBeNull().ShouldBeGreaterThan(0);
            if (OperatingSystem.IsLinux())
                recorded.KernelIdentity.ShouldBe(RepositoryRecoveryCommand.KernelIdentity(child.Id));
            else recorded.StartTicks.ShouldBe(RepositoryRecoveryCommand.StartTicks(child.Id));
            (await recorded.IsAliveAsync(new LandingGit(), CancellationToken.None)).ShouldBe(true);
            // A fresh lease provider on a plain LandingGit (as after the worker's death) is fenced for both checkouts, before
            // and after a confirmed recovery, which retains the live record.
            var fresh = new RepositoryMutationLease(new LandingGit());
            var heldBefore = await FencedAsync(fresh, fixture.Source, fixture.Repository);
            heldBefore.ShouldBeTrue("the live recorded child fences the source and the main checkout");
            var recovery = RepositoryRecoveryCommand.Run(fixture.Source, "--execute", "--confirm-descendants-exited");
            recovery.Exit.ShouldBe(3, recovery.Error + recovery.Output);
            recovery.Output.ShouldContain("retained (alive): ");
            recovery.Output.ShouldNotContain("recovered (");
            (await FencedAsync(fresh, fixture.Source, fixture.Repository)).ShouldBeTrue("recovery retains the live child's fence");
            (await File.ReadAllBytesAsync(recordPath)).ShouldBe(await File.ReadAllBytesAsync(liveSnapshot));
            LandingEvidence.Write(fixture.TaskId, "C24_recovery_worker", new
            {
                Child = child.Id, StartTicks = recorded.StartTicks, HeldSource = true, HeldMain = true, RecoveryExit = recovery.Exit,
            });
            var provider = new RepositoryMutationLease(fixture.Git);
            child.HasExited.ShouldBeFalse();
            unrelated.HasExited.ShouldBeFalse("worker recovery must not terminate an unrelated fixture process");
            child.HasExited.ShouldBeFalse("recovery must preserve the live recorded child");
            child.Kill(true);
            await child.WaitForExitAsync();
            await using (var after = await provider.TryAcquireAsync(fixture.Repository, CancellationToken.None))
                after.ShouldBeNull("worker death alone cannot acknowledge descendant completion");
            RecoverChildren(fixture.Source, 3); // Preview retains even confirmed-dead records.
            RecoverChildren(fixture.Source, 3, "--execute"); // Descendant confirmation is required.
            RecoverChildren(fixture.Source, 0, "--execute", "--confirm-descendants-exited");
            await using var recovered = await provider.TryAcquireAsync(fixture.Repository, CancellationToken.None);
            recovered.ShouldNotBeNull("explicit recovery after the owned tree exits must restore repository admission");
            File.Exists(Path.Combine(common, "antiphon", "landing.lock")).ShouldBeTrue();
            unrelated.HasExited.ShouldBeFalse();
            await fixture.AssertRemoteSourceAsync();
        }
        finally
        {
            if (child is not null) { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); child.Dispose(); }
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
            // The tree kills above stop at the hook's shell on Windows: its msys sleep was exec'd by
            // a fork stub that has exited. The scope's job reaches it, before the worker's pipes drain.
            leaks.KillAll();
            await Task.WhenAll(output, error);
            if (!unrelated.HasExited) unrelated.Kill(true);
            await unrelated.WaitForExitAsync();
        }
        await leaks.AssertNoneAliveAsync(TimeSpan.FromSeconds(5),
            "the hook's sleep must not outlive the test (run ae84478d antiphon all-group-118 completed-but-hung)");
    }

    // The recover-repository-children command (unit 23 of the 2026-11-22 plan) in this process.
    private static void RecoverChildren(string repository, int expectedExit, params string[] options)
    {
        var run = RepositoryRecoveryCommand.Run(repository, options);
        run.Exit.ShouldBe(expectedExit, run.Error + run.Output);
    }

    // True when no lease can be taken for any of the checkouts (each one tried is released at once).
    private static async Task<bool> FencedAsync(RepositoryMutationLease leases, params string[] repositories)
    {
        foreach (var repository in repositories)
        {
            var lease = await leases.TryAcquireAsync(repository, CancellationToken.None);
            if (lease is null) continue;
            await lease.DisposeAsync();
            return false;
        }
        return true;
    }

    [Test]
    public async Task C666_JournaledGitThatCannotStartLeavesNoStandingFence()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var git = new UnstartableGit(Path.Combine(fixture.Root, "no-such-git-executable"));

        // update-ref is journaled, so its record is written before Process.Start fails.
        await Should.ThrowAsync<System.ComponentModel.Win32Exception>(() =>
            git.RunAsync(fixture.Repository, ["update-ref", "refs/heads/c666-never", "HEAD"], CancellationToken.None));

        var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
        Directory.EnumerateFileSystemEntries(Path.Combine(common, "antiphon", "children")).ShouldBeEmpty(
            "a child that never started cannot need fencing, so its start record is removed");
        await using var admitted = await new RepositoryMutationLease(fixture.Git).TryAcquireAsync(fixture.Repository, CancellationToken.None);
        admitted.ShouldNotBeNull("a failed git start must not leave the repository permanently fenced");
        await fixture.AssertRemoteSourceAsync();
    }

    private sealed class UnstartableGit(string missingExecutable) : LandingGit
    {
        protected override void ConfigureProcess(ProcessStartInfo start) => start.FileName = missingExecutable;
    }

    [Test]
    [Arguments("io-after-create")]
    [Arguments("win32-unclassified")]
    public async Task C666_AmbiguousGitStartFailureKeepsTheStandingFence(string failure)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var git = new AmbiguousStartGit(failure);
        try
        {
            // Process.Start can throw after the native child exists (Windows builds the redirected
            // streams after CreateProcess). Only a definite pre-creation failure may drop the record.
            Exception? thrown = null;
            try { await git.RunAsync(fixture.Repository, ["update-ref", "refs/heads/c666-ambiguous", "HEAD"], CancellationToken.None); }
            catch (Exception ex) { thrown = ex; }
            if (failure == "io-after-create") thrown.ShouldBeOfType<IOException>();
            else thrown.ShouldBeOfType<System.ComponentModel.Win32Exception>();

            var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
            Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").ShouldHaveSingleItem(
                "an ambiguous start may have left a live child, so its start record must stand");
            await using var fenced = await new RepositoryMutationLease(fixture.Git).TryAcquireAsync(fixture.Repository, CancellationToken.None);
            fenced.ShouldBeNull("the retained start record fences admission until explicit recovery");
        }
        finally
        {
            if (git.Child is { } child)
            {
                using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await child.WaitForExitAsync(exit.Token);
                child.Dispose();
            }
        }
        await fixture.AssertRemoteSourceAsync();
    }

    /// <summary>Creates the real child (or not), then fails the way an ambiguous Process.Start can.</summary>
    private sealed class AmbiguousStartGit(string failure) : LandingGit
    {
        public Process? Child { get; private set; }

        protected override Process? StartProcess(ProcessStartInfo start)
        {
            if (failure == "io-after-create")
            {
                Child = Process.Start(start);
                throw new IOException("fixture: redirected stream setup failed after the child was created");
            }
            // A Win32 error that is not a known pre-creation CreateProcess/exec failure code.
            throw new System.ComponentModel.Win32Exception(4660);
        }
    }

    [Test]
    public async Task C448_V13_LeaseUsesCommonRepositoryIdentity()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var provider = new RepositoryMutationLease(fixture.Git);
        var otherProvider = new RepositoryMutationLease(fixture.Git);
        var first = await provider.TryAcquireAsync(fixture.Repository, CancellationToken.None);
        first.ShouldNotBeNull();
        await using (first)
        {
            provider.Owns(first, await fixture.Git.CommonDirectoryAsync(fixture.Source, CancellationToken.None)).ShouldBeTrue();
            otherProvider.Owns(first, first.CommonDirectory).ShouldBeFalse();
            (await otherProvider.TryAcquireAsync(fixture.Source, CancellationToken.None)).ShouldBeNull();
            await using var independent = await otherProvider.TryAcquireAsync(fixture.Remote, CancellationToken.None);
            independent.ShouldNotBeNull();
        }
        provider.Owns(first, first.CommonDirectory).ShouldBeFalse();
        File.Exists(Path.Combine(first.CommonDirectory, "antiphon", "landing.lock")).ShouldBeTrue();
        await using var reacquired = await otherProvider.TryAcquireAsync(fixture.Source, CancellationToken.None);
        reacquired.ShouldNotBeNull();
        await fixture.AssertRemoteSourceAsync();
    }

    // CARD-1076 V-3. A live tagged remote-prep push does not fence. Dead, reused and unknown records still do,
    // and the recovery sentence names the purpose and task.
    [Test]
    [Arguments("alive")]
    [Arguments("exited")]
    [Arguments("reused")]
    [Arguments("unknown")]
    [Timeout(30_000)]
    public async Task C1076_LiveTaggedPrepPushChildDoesNotFenceButDeadReusedOrUnknownStillDoes(string state)
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        var provider = new RepositoryMutationLease(fixture.Git);
        var taskId = Guid.NewGuid();
        var journal = await RepositoryChildJournal.BeginAsync(fixture.Repository,
            new RepositoryChildTag(taskId, RepositoryChildPurposes.RemotePrepPush), CancellationToken.None);
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 90" }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        try
        {
            if (state != "unknown")
                await journal.StartedAsync(child.Id, RepositoryRecoveryCommand.StartIdentity(child, state == "reused"), CancellationToken.None);
            if (state == "exited")
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }

            var common = await fixture.Git.CommonDirectoryAsync(fixture.Repository, CancellationToken.None);
            var recordPath = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").ShouldHaveSingleItem();
            await using var admitted = await provider.TryAcquireAsync(fixture.Source, CancellationToken.None);
            var described = await provider.DescribeUnavailableAsync(fixture.Source, CancellationToken.None);
            if (state == "alive")
            {
                admitted.ShouldNotBeNull();
                described.ShouldBeNull();
                File.Exists(recordPath).ShouldBeTrue();
            }
            else
            {
                admitted.ShouldBeNull();
                described.ShouldNotBeNull();
                described.ShouldContain("scripts/antiphon recover-repository-children");
                described.ShouldContain("purpose=remote-prep-push");
                described.ShouldContain(taskId.ToString("N"));
            }

            if (state != "exited") child.HasExited.ShouldBeFalse("admission never kills a recorded or reused PID");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            journal.Exited(child);
        }
    }
}
