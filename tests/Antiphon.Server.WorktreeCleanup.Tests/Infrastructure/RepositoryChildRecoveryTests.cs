using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-0448, CARD-0452, CARD-0661, CARD-1092. The server's child journal and lease fence against the recover-repository-children
/// command (Antiphon.Nightly.RepositoryChildRecovery, which replaced scripts/recover-repository-children.ps1 in unit 23 of the
/// 2026-11-22 plan), run in this process on real repositories, records and processes.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RepositoryChildRecoveryTests
{
    private const string Execute = "--execute";
    private const string Confirm = "--confirm-descendants-exited";

    [Test]
    [Timeout(11_000)]
    public async Task C2799_Command_clears_an_intent_without_a_pid_when_its_owner_is_gone(CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("antiphon-c452-intent");
        var start = RepositoryChildAdmissionTests.JournalWorker(repo, "intent");
        start.RedirectStandardOutput = true;
        using var owner = Process.Start(start)!;
        var error = owner.StandardError.ReadToEndAsync();
        var common = Path.Combine(repo.Path, ".git", "antiphon");
        var children = Path.Combine(common, "children");
        var command = "recover-repository-children --repository \"" + repo.Path + "\" --execute --confirm-descendants-exited";
        (int Exit, string Output, string Error) Run(params string[] flags) =>
            RepositoryRecoveryCommand.RunWithGit(repo.Path, (_, _) => new(0, Path.Combine(repo.Path, ".git")), flags);
        string entry;
        string live;
        try
        {
            (await owner.StandardOutput.ReadLineAsync(ct)).ShouldBe("ready");
            entry = Directory.GetFiles(children).Single();
            var result = Run(Execute, Confirm);
            result.Exit.ShouldBe(3);
            File.Exists(entry).ShouldBeTrue();
            live = result.Output;
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
            await owner.WaitForExitAsync();
        }
        (await error).ShouldBeEmpty();
        foreach (var flags in new[] { Array.Empty<string>(), [Execute], [Confirm] })
        {
            var preview = Run(flags);
            preview.Exit.ShouldBe(3);
            preview.Output.ShouldContain("retained (dead): " + entry);
            preview.Output.ShouldContain("pid=none");
            preview.Output.ShouldContain(File.GetLastWriteTimeUtc(entry).ToString("O"));
            preview.Output.ShouldContain(command);
            File.Exists(entry).ShouldBeTrue();
        }
        live.ShouldContain("retained (alive)");
        Run(Execute, Confirm).Exit.ShouldBe(0);
        File.Exists(entry).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(common, "child-locks")).ShouldBeEmpty();
    }

    [Test]
    [Timeout(11_000)]
    public async Task C2784_Command_keeps_a_living_child_whose_pid_it_cannot_see(CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("antiphon-c452-hidden");
        using var journal = await RepositoryChildJournal.BeginAsync(repo.Path, ct);
        using var child = StartSleeper(journal);
        try
        {
            await journal.StartedAsync(999999, DateTime.UtcNow.Ticks, ct);
            if (OperatingSystem.IsLinux()) journal.Dispose(); // Only the child keeps the inherited descriptor.
            var entry = Directory.GetFiles(Path.Combine(repo.Path, ".git", "antiphon", "children")).Single();
            var result = Recover(repo.Path, Execute, Confirm);
            child.HasExited.ShouldBeFalse();
            result.Exit.ShouldBe(3, result.Output);
            result.Output.ShouldContain("retained (alive): " + entry);
            result.Output.ShouldContain("pid=999999");
            File.Exists(entry).ShouldBeTrue();
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync();
            journal.Exited(child);
        }
    }

    [Test]
    public async Task C668_ConfirmedRecoveryRetainsLiveChildDespiteUtcDrift()
    {
        using var repo = new ScratchGitRepo("c668-drift");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        using var journal = await RepositoryChildJournal.BeginAsync(repo.Path, CancellationToken.None);
        using var child = StartSleeper();
        try
        {
            // Reproduce the 1.7 microsecond difference between Linux readers deterministically.
            var readerTicks = RepositoryRecoveryCommand.StartTicks(child.Id);
            await journal.StartedAsync(child.Id, readerTicks + (OperatingSystem.IsLinux() ? 17 : 0), CancellationToken.None);
            var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).Single();
            var bytes = await File.ReadAllBytesAsync(path);
            var result = Recover(repo.Path, Execute, Confirm);
            child.HasExited.ShouldBeFalse();
            File.Exists(path).ShouldBeTrue(result.Output + result.Error);
            result.Exit.ShouldBe(3);
            result.Output.ShouldContain("retained (alive)");
            (await File.ReadAllBytesAsync(path)).ShouldBe(bytes);
            await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
            lease.ShouldBeNull();
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }

    private sealed record LegacyChild(int SchemaVersion, string CommonDirectory, int? ProcessId, long? StartTicks);

    [Test]
    public async Task C668_LegacyJournalRetainsLivePidUntilExit()
    {
        using var repo = new ScratchGitRepo("c668-legacy");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var directory = Directory.CreateDirectory(Path.Combine(common, "antiphon", "children"));
        var path = Path.Combine(directory.FullName, "legacy.json");
        using var child = StartSleeper();
        try
        {
            var ticks = RepositoryRecoveryCommand.StartTicks(child.Id);
            foreach (var offset in OperatingSystem.IsLinux() ? new[] { 0, 17 } : new[] { 0 })
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new LegacyChild(1, common, child.Id, ticks + offset));
                await File.WriteAllBytesAsync(path, bytes);
                var finding = (await new RepositoryChildJournalInspector(git)
                    .InspectCommonAsync(common, TimeSpan.Zero, DateTimeOffset.UtcNow, CancellationToken.None)).Findings.Single();
                finding.State.ShouldBe(OperatingSystem.IsLinux() ? JournalRecordState.Unknown : JournalRecordState.Alive);
                var result = Recover(repo.Path, Execute, Confirm);
                result.Exit.ShouldBe(3, result.Output + result.Error);
                result.Output.ShouldContain(OperatingSystem.IsLinux() ? "retained (unknown)" : "retained (alive)");
                (await File.ReadAllBytesAsync(path)).ShouldBe(bytes);
                child.HasExited.ShouldBeFalse();
            }
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        var after = Recover(repo.Path, Execute, Confirm);
        after.Exit.ShouldBe(OperatingSystem.IsLinux() ? 3 : 0, after.Output + after.Error);
        after.Output.ShouldContain(OperatingSystem.IsLinux() ? "retained (unknown)" : "recovered (dead)");
        await using var lease = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        (lease is null).ShouldBe(OperatingSystem.IsLinux());
        File.Exists(path).ShouldBe(OperatingSystem.IsLinux());
    }

    [Test]
    public async Task C668_OnlyTheIdentityReaderRecognizesAnotherBootWithoutALock()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var repo = new ScratchGitRepo("c668-boot");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(common, "antiphon", "children")).FullName, "child.json");
        var current = RepositoryRecoveryCommand.CurrentChild(common);
        var tick = current.KernelIdentity.ShouldNotBeNull().Split('/')[1];
        var malformed = current with { KernelIdentity = "broken" };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(malformed));
        (await malformed.IsAliveAsync(git, CancellationToken.None)).ShouldBeNull();
        var refused = Recover(repo.Path, Execute, Confirm);
        refused.Exit.ShouldBe(3);
        refused.Output.ShouldContain("retained (unknown)");
        File.Exists(path).ShouldBeTrue();

        var previous = current with { KernelIdentity = Guid.NewGuid().ToString("D") + "/" + tick };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(previous));
        (await previous.IsAliveAsync(git, CancellationToken.None)).ShouldBe(false);
        var recovered = Recover(repo.Path, Execute, Confirm);
        recovered.Exit.ShouldBe(3, recovered.Output + recovered.Error);
        recovered.Output.ShouldContain("retained (unknown)");
        File.Exists(path).ShouldBeTrue();
    }

    [Test]
    public void C668_UnreadableProcDoesNotProveDeath()
    {
        var boot = Guid.NewGuid().ToString("D");
        var identity = boot + "/1";
        LinuxProcessIdentity.ObserveJournal(1, identity, _ => throw new FileNotFoundException())
            .ShouldBe(LinuxChildState.Unknown);
        LinuxProcessIdentity.ObserveJournal(1, identity, path => path.EndsWith("/stat", StringComparison.Ordinal)
            ? throw new UnauthorizedAccessException() : boot).ShouldBe(LinuxChildState.Unknown);
        LinuxProcessIdentity.ObserveJournal(1, identity, path => path.EndsWith("/stat", StringComparison.Ordinal)
            ? "truncated" : boot).ShouldBe(LinuxChildState.Unknown);
    }

    [Test]
    public async Task C668_JournalKeepsLegacyUtcTicks()
    {
        using var repo = new ScratchGitRepo("c668-rollback");
        var common = await new LandingGit().CommonDirectoryAsync(repo.Path, CancellationToken.None);
        using var child = Process.GetCurrentProcess();
        using var journal = await RepositoryChildJournal.BeginAsync(repo.Path, CancellationToken.None);
        await journal.StartedAsync(child, CancellationToken.None);
        var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).Single();
        var bytes = await File.ReadAllBytesAsync(path);
        JsonSerializer.Deserialize<LegacyChild>(bytes).ShouldBe(
            new LegacyChild(1, common, child.Id, child.StartTime.ToUniversalTime().Ticks));
        if (OperatingSystem.IsLinux())
            JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("KernelIdentity").GetString()
                .ShouldBe(RepositoryRecoveryCommand.KernelIdentity(child.Id));
        else JsonSerializer.Deserialize<JsonElement>(bytes).TryGetProperty("KernelIdentity", out _).ShouldBeFalse();
        var result = Recover(repo.Path, Execute, Confirm);
        result.Exit.ShouldBe(3);
        result.Output.ShouldContain("retained (alive)");
        (await File.ReadAllBytesAsync(path)).ShouldBe(bytes);
    }

    [Test]
    public async Task C452_R3_FirstSaveCrashLeavesNoAdmissionFence()
    {
        using var repo = new ScratchGitRepo("antiphon-c452-first");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var staged = await CrashBeforeReplaceAsync(repo.Path, "first", repo.WorktreeRoot);
        var expectedStaging = Path.Combine(common, "antiphon", "children-staging") + Path.DirectorySeparatorChar;
        staged.StartsWith(expectedStaging, StringComparison.Ordinal).ShouldBeTrue();
        var stagedBytes = await File.ReadAllBytesAsync(staged);
        JsonSerializer.Deserialize<RepositoryChildJournal.ChildRecord>(stagedBytes).ShouldNotBeNull();
        Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).ShouldBeEmpty();
        var provider = new RepositoryMutationLease(git);
        await using (var admission = await provider.TryAcquireAsync(repo.Path, CancellationToken.None))
            admission.ShouldNotBeNull();
        Recover(repo.Path).Exit.ShouldBe(0);
        Recover(repo.Path, Execute, Confirm).Exit.ShouldBe(0);
        (await File.ReadAllBytesAsync(staged)).ShouldBe(stagedBytes);
    }

    [Test]
    public async Task C452_R3_UpdateCrashKeepsLastCommittedFence()
    {
        foreach (var cut in new[] { "started", "completed" })
        {
            using var repo = new ScratchGitRepo("antiphon-c452-update");
            var git = new LandingGit();
            var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
            var staged = await CrashBeforeReplaceAsync(repo.Path, cut, repo.WorktreeRoot);
            var stagedBytes = await File.ReadAllBytesAsync(staged);
            var record = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
            var oldBytes = await File.ReadAllBytesAsync(record);
            var old = JsonSerializer.Deserialize<RepositoryChildJournal.ChildRecord>(oldBytes).ShouldNotBeNull();
            if (cut == "started") old.ProcessId.ShouldBeNull();
            else { old.ProcessId.ShouldNotBeNull(); old.Completed.ShouldBeFalse(); }
            var provider = new RepositoryMutationLease(git);
            (await provider.DescribeUnavailableAsync(repo.Path, CancellationToken.None)).ShouldNotBeNull();
            (await File.ReadAllBytesAsync(record)).ShouldBe(oldBytes);
            Recover(repo.Path).Exit.ShouldBe(3);
            Recover(repo.Path, Execute).Exit.ShouldBe(3);
            var confirmed = Recover(repo.Path, Execute, Confirm);
            confirmed.Exit.ShouldBe(0);
            File.Exists(record).ShouldBeFalse();
            await using var admission = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
            admission.ShouldNotBeNull();
            (await File.ReadAllBytesAsync(staged)).ShouldBe(stagedBytes);
        }
    }

    [Test]
    public async Task C452_R3_UnknownInsideChildrenRemainsFenced()
    {
        foreach (var name in new[] { "injected.json.tmp", "injected.json" })
        {
            using var repo = new ScratchGitRepo("antiphon-c452-unknown");
            var git = new LandingGit();
            var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
            var children = Path.Combine(common, "antiphon", "children");
            Directory.CreateDirectory(children);
            var sentinel = Path.Combine(children, name);
            var bytes = System.Text.Encoding.UTF8.GetBytes("unrecognized child record");
            await File.WriteAllBytesAsync(sentinel, bytes);
            var staging = Path.Combine(common, "antiphon", "children-staging");
            Directory.CreateDirectory(staging);
            var sibling = Path.Combine(staging, "unrelated.tmp");
            await File.WriteAllTextAsync(sibling, "owned staging bytes");
            await using (var fenced = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None))
                fenced.ShouldBeNull();
            foreach (var options in new[] { Array.Empty<string>(), [Execute], [Execute, Confirm] })
            {
                var run = Recover(repo.Path, options);
                run.Exit.ShouldBe(3);
                run.Output.ShouldContain("retained (unknown): " + sentinel);
                (await File.ReadAllBytesAsync(sentinel)).ShouldBe(bytes);
                (await File.ReadAllTextAsync(sibling)).ShouldBe("owned staging bytes");
            }
        }
    }

    [Test]
    [Arguments("alive")]
    [Arguments("reused")]
    [Arguments("unknown")]
    [Arguments("malformed")]
    [Arguments("torn")]
    [Arguments("wrong-repository")]
    [Arguments("busy")]
    public async Task C448_D1_RecoveryPreservesLiveOrAmbiguousEvidence(string state)
    {
        using var repo = new ScratchGitRepo("antiphon-journal-recovery");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var provider = new RepositoryMutationLease(git);
        await using var busy = state == "busy" ? await provider.TryAcquireAsync(repo.Path, CancellationToken.None) : null;
        // The process reusing the PID must not inherit the original child's lock.
        using var child = StartSleeper();
        using var journal = await RepositoryChildJournal.BeginAsync(repo.Path, CancellationToken.None);
        try
        {
            if (state != "unknown") await journal.StartedAsync(child, CancellationToken.None);
            var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
            if (state == "reused")
            {
                await RepositoryRecoveryCommand.SimulateReuseAsync(path);
                journal.Dispose();
            }
            if (state == "malformed") await File.WriteAllTextAsync(path, "invalid json");
            if (state == "torn") { File.Move(path, path + ".tmp"); path += ".tmp"; }
            if (state == "wrong-repository")
                await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(
                    new RepositoryChildJournal.ChildRecord(1, repo.WorktreeRoot, child.Id, child.StartTime.ToUniversalTime().Ticks)));
            var retainedHash = SHA256.HashData(await File.ReadAllBytesAsync(path));
            var recoverable = state == "reused";
            var run = Recover(repo.Path, Execute, Confirm);
            run.Exit.ShouldBe(recoverable ? 0 : 3, run.Error + run.Output);
            if (state == "alive") run.Output.ShouldContain("retained (alive): " + path);
            if (state == "reused") run.Output.ShouldContain((OperatingSystem.IsLinux() ? "recovered (dead): " : "recovered (reused): ") + path);
            if (state == "busy")
            {
                run.Output.ShouldBeEmpty("a held lease refuses before any record is read");
                run.Error.ShouldStartWith("WARNING: Repository recovery refused: ");
            }
            Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children")).Count().ShouldBe(recoverable ? 0 : 1);
            if (!recoverable) SHA256.HashData(await File.ReadAllBytesAsync(path)).ShouldBe(retainedHash);
            File.Exists(Path.Combine(common, "antiphon", "landing.lock")).ShouldBeTrue();
            child.HasExited.ShouldBeFalse("recovery never kills a live or reused PID");
            await using var admission = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
            if (recoverable) admission.ShouldNotBeNull();
            else admission.ShouldBeNull();
            if (state == "busy")
            {
                journal.Dispose();
                File.Delete(path); // Isolate the landing.lock control from the prior entry.
                var completed = await RepositoryChildJournal.BeginAsync(repo.Path, CancellationToken.None);
                var completedPath = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
                await File.WriteAllTextAsync(completedPath, JsonSerializer.Serialize(
                    new RepositoryChildJournal.ChildRecord(1, common, 999999, null, Completed: true)));
                completed.Dispose();
                var completedBytes = await File.ReadAllBytesAsync(completedPath);
                RecoverChildren(repo.Path, 3, Execute, Confirm);
                (await File.ReadAllBytesAsync(completedPath)).ShouldBe(completedBytes);
                child.HasExited.ShouldBeFalse();
                await busy!.DisposeAsync();
                RecoverChildren(repo.Path, 0, Execute, Confirm);
            }
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync();
        }
    }

    // CARD-0661. A fast child's owner saw its exact handle exit before reading a start identity and
    // saved Completed=true with no StartTicks; the owner then crashed before draining its output.
    // A live lock keeps the record fencing admission, and
    // the explicit command recovers it only after --execute --confirm-descendants-exited. It must never
    // look up the recorded PID's start time: that PID may be reused and Linux start times are
    // unstable across readers (CARD-0668). Incomplete or foreign completed records stay retained.
    [Test]
    [Arguments("completed")]
    [Arguments("completed-without-pid")]
    [Arguments("completed-wrong-repository")]
    public async Task C661_CompletedRecordIsRecoveredOnlyUnderExplicitConfirmation(string state)
    {
        using var repo = new ScratchGitRepo("antiphon-journal-completed");
        var git = new LandingGit();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        using var journal = await RepositoryChildJournal.BeginAsync(repo.Path, CancellationToken.None);
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("--version");
        int exitedId;
        using (var exited = Process.Start(start)!)
        {
            await exited.StandardOutput.ReadToEndAsync();
            await exited.WaitForExitAsync();
            exitedId = exited.Id;
        }
        var path = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(new RepositoryChildJournal.ChildRecord(1,
            state == "completed-wrong-repository" ? repo.WorktreeRoot : common,
            state == "completed-without-pid" ? null : exitedId, null, Completed: true)));
        var retainedBytes = await File.ReadAllBytesAsync(path);
        // Server path: every fresh provider (as after a restart) stays fenced and names the recovery.
        foreach (var provider in new[] { new RepositoryMutationLease(git), new RepositoryMutationLease(git) })
        {
            await using (var fenced = await provider.TryAcquireAsync(repo.Path, CancellationToken.None))
                fenced.ShouldBeNull("a completed root cannot prove its descendants exited");
            (await provider.DescribeUnavailableAsync(repo.Path, CancellationToken.None)).ShouldNotBeNull();
        }
        File.Exists(path).ShouldBeTrue("the live owner still holds its lock");
        journal.Dispose();
        using var unrelated = StartSleeper();
        try
        {

        // Command path: preview and unconfirmed execution retain it.
        RecoverChildren(repo.Path, 3);
        (await File.ReadAllBytesAsync(path)).ShouldBe(retainedBytes);
        RecoverChildren(repo.Path, 3, Execute);
        (await File.ReadAllBytesAsync(path)).ShouldBe(retainedBytes);
        File.Exists(path).ShouldBeTrue("recovery requires explicit descendant confirmation");
        unrelated.HasExited.ShouldBeFalse();

        var recoverable = state == "completed";
        var confirmed = Recover(repo.Path, Execute, Confirm);
        confirmed.Exit.ShouldBe(recoverable ? 0 : 3, confirmed.Error + confirmed.Output);
        confirmed.Output.ShouldContain(recoverable ? "recovered (completed): " + path : "retained (unknown): " + path);
        File.Exists(path).ShouldBe(!recoverable);
        await using var admission = await new RepositoryMutationLease(git).TryAcquireAsync(repo.Path, CancellationToken.None);
        if (recoverable) admission.ShouldNotBeNull("a confirmed completed record no longer fences the repository");
        else admission.ShouldBeNull("an incomplete or foreign completed record stays retained");
        if (!recoverable) (await File.ReadAllBytesAsync(path)).ShouldBe(retainedBytes);
        unrelated.HasExited.ShouldBeFalse();
        }
        finally
        {
            if (!unrelated.HasExited) unrelated.Kill(entireProcessTree: true);
            await unrelated.WaitForExitAsync();
        }
    }

    // Windows qualification 28bbb58e: git --path-format=absolute printed
    // C:/Users/.../real parent/admin while the canonical path was C:\Users\...\real parent\admin.
    [Test]
    public void C452_R2_ForwardSlashDriveLetterGitOutputMatchesCanonicalForm()
    {
        const string raw = "C:/Users/lndco/AppData/Local/Temp/antiphon-c452-alias-trees/real parent/admin";
        const string canonical = "C:\\Users\\lndco\\AppData\\Local\\Temp\\antiphon-c452-alias-trees\\real parent\\admin";
        SameGitCommonPath(raw, canonical).ShouldBeTrue();
    }

    private static bool SameGitCommonPath(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() || HasWindowsDrive(left) || HasWindowsDrive(right)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(FoldGitSeparators(left), FoldGitSeparators(right), comparison);
    }

    private static string FoldGitSeparators(string path) => path.Replace('\\', '/').TrimEnd('/');

    private static bool HasWindowsDrive(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    [Test]
    public async Task C452_R2_AliasRecoveryUsesCanonicalCommonDirectory()
    {
        using var repo = new ScratchGitRepo("antiphon-c452-alias");
        await repo.CommitFileAsync("seed.txt", "seed");
        var realParent = Path.Combine(repo.WorktreeRoot, "real parent");
        var aliasParent = Path.Combine(repo.WorktreeRoot, "alias parent");
        Directory.CreateDirectory(realParent);
        var admin = Path.Combine(realParent, "admin");
        Directory.Move(Path.Combine(repo.Path, ".git"), admin);
        if (OperatingSystem.IsWindows())
            (await RunProcessAsync("cmd.exe", ["/c", "mklink", "/J", Path.GetFullPath(aliasParent), Path.GetFullPath(realParent)])).Exit.ShouldBe(0);
        else Directory.CreateSymbolicLink(aliasParent, realParent);
        var realCheckout = Path.Combine(realParent, "checkout");
        if (OperatingSystem.IsWindows())
            (await RunProcessAsync("cmd.exe", ["/c", "mklink", "/J", Path.GetFullPath(realCheckout), Path.GetFullPath(repo.Path)])).Exit.ShouldBe(0);
        else Directory.CreateSymbolicLink(realCheckout, repo.Path);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(repo.Path, ".git"), "gitdir: " + Path.Combine(aliasParent, "admin") + "\n");
            var linked = Path.Combine(repo.WorktreeRoot, "linked");
            await repo.GitAsync("worktree", "add", "-b", "linked", linked, "HEAD");
            var raw = (await repo.GitReadAsync("rev-parse", "--path-format=absolute", "--git-common-dir")).Trim();
            var git = new LandingGit();
            var canonical = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
            Console.WriteLine("C452_ALIAS raw={0} canonical={1} expected={2}", JsonSerializer.Serialize(raw),
                JsonSerializer.Serialize(canonical), JsonSerializer.Serialize(Path.GetFullPath(admin)));
            canonical.ShouldBe(Path.GetFullPath(admin));
            // Git may resolve the alias and still print '/' (--path-format=absolute on
            // Windows). LandingGit and the recovery command already canonicalize that
            // spelling. On Linux, git realpaths before rev-parse, so the command is shown
            // the alias through its git seam and must canonicalize it the same way.
            Antiphon.Nightly.NightlyGit recoveryGit = Antiphon.Nightly.NightlyNativeGit.Run;
            if (!raw.Contains("alias parent", StringComparison.Ordinal))
            {
                SameGitCommonPath(raw, canonical).ShouldBeTrue();
                if (OperatingSystem.IsLinux())
                {
                    var alias = Path.Combine(aliasParent, "admin");
                    recoveryGit = (directory, arguments) =>
                        arguments.SequenceEqual(["rev-parse", "--path-format=absolute", "--git-common-dir"])
                            ? new Antiphon.Nightly.NightlyGitResult(0, alias + Environment.NewLine)
                            : Antiphon.Nightly.NightlyNativeGit.Run(directory, arguments);
                }
            }
            else raw.ShouldContain("alias parent");
            (int Exit, string Output, string Error) RecoverAliased(params string[] options) =>
                RepositoryRecoveryCommand.RunWithGit(repo.Path, recoveryGit, options);
            (await RepositoryChildJournal.BeginAsync(repo.Path, CancellationToken.None)).Dispose();
            var record = Directory.EnumerateFiles(Path.Combine(canonical, "antiphon", "children"), "*.json").Single();
            var complete = new RepositoryChildJournal.ChildRecord(1, canonical, 999999, null, Completed: true);
            await File.WriteAllTextAsync(record, JsonSerializer.Serialize(complete));
            var bytes = await File.ReadAllBytesAsync(record);
            RecoverAliased().Exit.ShouldBe(3);
            (await File.ReadAllBytesAsync(record)).ShouldBe(bytes);
            RecoverAliased(Execute).Exit.ShouldBe(3);
            (await File.ReadAllBytesAsync(record)).ShouldBe(bytes);
            var confirmed = RecoverAliased(Execute, Confirm);
            confirmed.Exit.ShouldBe(0, confirmed.Error + confirmed.Output);
            File.Exists(record).ShouldBeFalse();
            File.Exists(Path.Combine(canonical, "antiphon", "landing.lock")).ShouldBeTrue();
            var provider = new RepositoryMutationLease(git);
            foreach (var path in new[] { repo.Path, linked, Path.Combine(aliasParent, "checkout") })
            {
                await using var lease = await provider.TryAcquireAsync(path, CancellationToken.None);
                lease.ShouldNotBeNull();
            }
            using var foreign = new ScratchGitRepo("antiphon-c452-foreign");
            var foreignCommon = await git.CommonDirectoryAsync(foreign.Path, CancellationToken.None);
            var foreignRecord = new RepositoryChildJournal.ChildRecord(1, foreignCommon, 999999, null, Completed: true);
            RepositoryChildLock.Create(record).Dispose();
            await File.WriteAllTextAsync(record, JsonSerializer.Serialize(foreignRecord));
            var foreignBytes = await File.ReadAllBytesAsync(record);
            RecoverAliased(Execute, Confirm).Exit.ShouldBe(3);
            (await File.ReadAllBytesAsync(record)).ShouldBe(foreignBytes);
            Directory.Exists(foreign.Path).ShouldBeTrue();
            File.Delete(record);
            await using var after = await provider.TryAcquireAsync(repo.Path, CancellationToken.None);
            after.ShouldNotBeNull();
        }
        finally
        {
            Directory.Delete(realCheckout, recursive: false);
            Directory.Delete(aliasParent, recursive: false);
        }
    }

    // CARD-1092. A tagged journal stores the dashed JSON guid. The preview suffix and the lease
    // fence sentence both print that same id as 32 hex digits.
    [Test]
    public async Task C1092_TaggedJournalPreviewUsesTheFenceTaskGuid()
    {
        using var repo = new ScratchGitRepo("antiphon-c1092-suffix");
        var git = new LandingGit();
        var taskId = Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890");
        (await RepositoryChildJournal.BeginAsync(repo.Path,
            new RepositoryChildTag(taskId, RepositoryChildPurposes.RemotePrepPush), CancellationToken.None)).Dispose();
        var common = await git.CommonDirectoryAsync(repo.Path, CancellationToken.None);
        var recordPath = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
        var json = await File.ReadAllTextAsync(recordPath);
        json.ShouldContain(taskId.ToString("D"));
        json.ShouldNotContain(taskId.ToString("N"));

        var described = await new RepositoryMutationLease(git).DescribeUnavailableAsync(repo.Path, CancellationToken.None);
        var fenceSuffix = "(purpose=" + RepositoryChildPurposes.RemotePrepPush + " task=" + taskId.ToString("N") + ")";
        described.ShouldNotBeNull().ShouldContain(fenceSuffix);
        described.ShouldNotContain(taskId.ToString("D"));
        described.ShouldEndWith("; run scripts/antiphon recover-repository-children --repository \"" + repo.Path + "\"");

        var preview = Recover(repo.Path);
        preview.Exit.ShouldBe(3, preview.Error + preview.Output);
        var commandSuffix = " purpose=" + RepositoryChildPurposes.RemotePrepPush + " task=" + taskId.ToString("N");
        preview.Output.ShouldContain("retained (dead): " + recordPath + commandSuffix);
        preview.Output.ShouldNotContain(taskId.ToString("D"));
        preview.Output.ShouldContain(Antiphon.Nightly.RepositoryChildRecovery.Hint(repo.Path));
    }

    private static (int Exit, string Output, string Error) Recover(string repository, params string[] options) =>
        RepositoryRecoveryCommand.Run(repository, options);

    private static void RecoverChildren(string repository, int expectedExit, params string[] options)
    {
        var result = Recover(repository, options);
        result.Exit.ShouldBe(expectedExit, result.Error + result.Output);
    }

    private static Process StartSleeper(RepositoryChildJournal? journal = null)
    {
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 90" }) start.ArgumentList.Add(arg);
        return journal is null ? Process.Start(start)! : journal.Start(start);
    }

    private static async Task<string> CrashBeforeReplaceAsync(string repository, string cut, string readyRoot)
    {
        var ready = Path.Combine(readyRoot, "journal-ready-" + Guid.NewGuid().ToString("N") + ".json");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(RepositoryChildRecoveryTests).Assembly.Location);
        start.Environment[RepositoryJournalCrashWorker.Marker] = JsonSerializer.Serialize(
            new RepositoryJournalCrashWorker.Request(repository, ready, cut));
        // Start the first-save worker before discovery so the readiness deadline covers the crash fixture.
        // A caller-supplied startup hook keeps its usual order and the assembly hook handles dispatch.
        if (cut == "first"
            && (!start.Environment.TryGetValue(StartupHook.Variable, out var hooks) || string.IsNullOrEmpty(hooks)))
            start.Environment[StartupHook.Variable] = typeof(StartupHook).Assembly.Location;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(ready))
            {
                if (child.HasExited) throw new InvalidOperationException("Journal worker exited before barrier: " + await error);
                await Task.Delay(50, budget.Token);
            }
            using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(ready));
            evidence.RootElement.GetProperty("worker").GetInt32().ShouldBe(child.Id);
            var temporary = evidence.RootElement.GetProperty("temporary").GetString().ShouldNotBeNull();
            var priorHash = evidence.RootElement.GetProperty("previousHash").GetString();
            File.Exists(temporary).ShouldBeTrue();
            child.Kill(entireProcessTree: false);
            await child.WaitForExitAsync();
            if (priorHash is not null)
            {
                var common = await new LandingGit().CommonDirectoryAsync(repository, CancellationToken.None);
                var record = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(record))).ShouldBe(priorHash);
            }
            return temporary;
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            await Task.WhenAll(output, error);
        }
    }

    private static async Task<(int Exit, string Output, string Error)> RunProcessAsync(string executable, string[] arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(budget.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            throw;
        }
        return (child.ExitCode, await output, await error);
    }
}
