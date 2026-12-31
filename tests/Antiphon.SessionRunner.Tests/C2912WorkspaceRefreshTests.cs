using System.Diagnostics;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor.
public sealed class C2912WorkspaceRefreshTests
{
    private const string Ref = "refs/remotes/origin/feat/pending";
    private const string Lock = Ref + ".lock";

    // Each world has a real clone and Git. Supply the mixed-uid observer's reply even on a host
    // without the image helper. A holders-only probe cannot authorize an unlink.
    private sealed class Observer : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        internal Func<string, HolderScan>? Inspect { get; init; }
        internal static HolderScan Clear => new(true, [], new(5000, 0, false, ""));
        public HolderScan Scan(string path) => Inspect?.Invoke(path) ?? Clear;
        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }

    private static string BlockFetch(C0824SlotScratch scratch, int minutes)
    {
        ScratchGit.CreateBranch(scratch.Origin, "feat/pending", scratch.Base);
        Plant(scratch.Clone, ".git/" + Lock, "reserved", T0.AddMinutes(-minutes).UtcDateTime);
        return Path.Combine(scratch.Clone, ".git", Lock);
    }

    private static PhoneHomeWorkspaceSlotReleaseRequest Settled(WorkspaceSlotLease lease, Guid task) =>
        new(lease.SlotId, lease.Generation, task, TaskSettled: true);

    private static WorkspaceSlotPoolSummary Heartbeat(RunnerWorkspaceSlotPool pool) =>
        JsonSerializer.Deserialize<WorkspaceSlotPoolSummary>(
            JsonSerializer.Serialize(pool.Ledger().PoolSummary(100)))!;

    [Test]
    public async Task Stale_ref_lock_is_healed_and_the_real_atomic_fetch_retried(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(processes: new Observer());
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var path = BlockFetch(scratch, 11);
        Plant(scratch.Clone, ".git/config.lock", "other", OldMtime);

        var result = await pool.ReleaseAsync(Settled(lease, TaskA), ct);
        File.ReadAllText(Path.Combine(scratch.Clone, ".git/config.lock")).ShouldBe("other");
        if (!OperatingSystem.IsLinux())
        {
            result.Outcome.ShouldBe("deferred");
            File.Exists(path).ShouldBeTrue();
            Heartbeat(pool).Degraded.ShouldBeTrue();
            return;
        }
        result.Outcome.ShouldBe("released", result.Detail);
        File.Exists(path).ShouldBeFalse();
        ScratchGit.RefSha(scratch.Clone, Ref).ShouldBe(scratch.Base);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        Heartbeat(pool).Degraded.ShouldBeFalse();
    }

    [Test]
    [Arguments("held")]
    [Arguments("fresh")]
    [Arguments("incomplete")]
    [Arguments("unprivileged")]
    [Arguments("git")]
    [Arguments("worktree git")]
    [Arguments("hard link")]
    [Arguments("mount")]
    [Arguments("configured age")]
    public async Task Uncertain_lock_keeps_lease_and_names_file_until_next_sweep(string cause, CancellationToken ct)
    {
        using var scratch = Create();
        var observed = false;
        var path = Path.Combine(scratch.Clone, ".git", Lock);
        var observer = new Observer
        {
            Inspect = target =>
            {
                if (target == path)
                {
                    observed = true;
                    if (cause == "held" && OperatingSystem.IsLinux())
                    {
                        var scan = new ProcWorkspaceSlotProcessProbe().Scan(path, ct);
                        scan.Holders.ShouldContain(h => h.Pid == Environment.ProcessId && h.Kind == "fd");
                        return scan;
                    }
                    if (cause == "incomplete") return Observer.Clear with { Complete = false };
                    if (cause == "unprivileged") return new(true, []);
                }
                if (cause == "git" && target == scratch.Clone || cause == "worktree git" && target == scratch.Worktrees)
                    return new(true, [new(123, "/usr/bin/git", "cwd")], Observer.Clear.Observation);
                return Observer.Clear;
            },
        };
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 0), processes: observer);
        if (cause == "configured age") pool.Settings.StaleGitLockMinutes = 12;
        var request = scratch.RequestA();
        var lease = await pool.LeaseAsync(request, ct);
        BlockFetch(scratch, cause == "fresh" ? 10 : 11);
        if (cause == "hard link") NativeHardLink.Create(Path.Combine(scratch.Root, "alias"), path);
        if (cause == "mount") pool.ReadMounts = () => [Path.GetDirectoryName(path)!];
        using (var handle = cause == "held" ? File.OpenRead(path) : null)
        {
            var result = await pool.ReleaseAsync(Settled(lease, TaskA), ct);
            File.ReadAllText(path).ShouldBe("reserved");
            result.Outcome.ShouldBe("deferred");
            result.Detail.ShouldNotBeNull().ShouldContain("lock");
            result.Detail!.ShouldContain("pending.lock");
            if (OperatingSystem.IsLinux() && cause == "held") observed.ShouldBeTrue();
            var summary = Heartbeat(pool);
            summary.Degraded.ShouldBeTrue();
            JsonSerializer.Serialize(summary).ShouldContain("pending.lock");
            await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct));
            var blocked = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
            blocked.Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
        }
        File.Delete(path);
        await pool.MaintainAsync(ct);
        Heartbeat(pool).Degraded.ShouldBeFalse();
        pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        (await pool.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldBe(lease.Path);
    }

    [Test]
    public async Task Two_network_failures_hold_clean_slots_across_restart_then_recheck_dirt(CancellationToken ct)
    {
        using var scratch = Create();
        var settings = Settings(s => s.LingerRetries = 0);
        using var pool = scratch.Pool(settings);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        const string message = "Could not resolve host: example.invalid";
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"),
            $"fatal: unable to access 'https://private-user@example.invalid/repo': {message}", remaining: 2));
        var first = await pool.ReleaseAsync(Settled(a, TaskA), ct);
        first.Outcome.ShouldBe("deferred");
        Heartbeat(pool).Degraded.ShouldBeFalse();
        var second = await pool.ReleaseAsync(Settled(b, TaskB), ct);

        second.Outcome.ShouldBe("deferred");
        second.Detail.ShouldNotBeNull().ShouldContain("network");
        second.Detail!.ShouldContain(message);
        second.Detail.ShouldNotContain("private-user");
        using var restarted = scratch.Pool(settings);
        Heartbeat(restarted).Degraded.ShouldBeTrue();
        var state = restarted.Ledger();
        var pending = state.Slot(b.SlotId)!;
        pending.State.ShouldBe(WorkspaceSlotStates.Leased);
        pending.ReleaseRequested.ShouldBeTrue();
        pending.LeaseGeneration.ShouldBe(b.Generation);
        state.QuarantinedDirectories.ShouldNotContain(q => q.Path == b.Path);
        Plant(b.Path, "unpublished.txt", "keep");
        await restarted.MaintainAsync(ct);
        Heartbeat(restarted).Degraded.ShouldBeFalse();
        File.ReadAllText(Path.Combine(b.Path, "unpublished.txt")).ShouldBe("keep");
        restarted.Ledger().QuarantinedDirectories.Single(q => q.Path == b.Path).Reason.ShouldBe("dirty");
        restarted.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
    }

    [Test]
    [Arguments("index.lock")]
    [Arguments("HEAD.lock")]
    [Arguments("packed-refs.lock")]
    [Arguments("config.lock")]
    [Arguments("../outside.lock")]
    [Arguments("refs/../config.lock")]
    [Arguments("other.lock")]
    [Arguments("refs/remotes/origin/link.lock")]
    [Arguments("refs/remotes/origin/linked/name.lock")]
    [Arguments("remote")]
    public async Task Only_exact_local_git_lock_diagnostic_can_authorize_removal(string name, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(processes: new Observer());
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var git = Path.Combine(scratch.Clone, ".git");
        var path = Path.Combine(git, name == "remote" ? "config.lock" : name);
        var linked = name.Contains("link");
        if (linked && OperatingSystem.IsLinux())
        {
            Plant(scratch.Root, "name.lock", "other", OldMtime);
            Directory.CreateDirectory(Path.Combine(git, "refs/remotes/origin"));
            if (name.EndsWith("link.lock")) File.CreateSymbolicLink(path, Path.Combine(scratch.Root, "name.lock"));
            else Directory.CreateSymbolicLink(Path.GetDirectoryName(path)!, scratch.Root);
        }
        else Plant(Path.GetDirectoryName(path)!, Path.GetFileName(path), "other", OldMtime);
        var prefix = name == "remote" ? "remote: fatal: " : "fatal: ";
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"),
            prefix + $"Unable to create '{path}': File exists."));
        var result = await pool.ReleaseAsync(Settled(lease, TaskA), ct);
        if (OperatingSystem.IsLinux() && name is "index.lock" or "HEAD.lock" or "packed-refs.lock" or "config.lock")
        {
            result.Outcome.ShouldBe("released");
            File.Exists(path).ShouldBeFalse();
            return;
        }
        File.ReadAllText(path).ShouldBe("other");
        result.Outcome.ShouldBe("deferred");
        result.Detail.ShouldNotBeNull().ShouldContain(".lock");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Fetch_stop_allows_git_to_unlink_its_prepared_ref(bool stopping, CancellationToken ct)
    {
        using var scratch = Create();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var path = Path.Combine(scratch.Clone, ".git", Lock);
        // Pause the fetch child at a real Git ref transaction. The prepare acknowledgement
        // guarantees Git is holding its lock before the runner starts the timeout.
        Process? Start(ProcessStartInfo start)
        {
            start.ArgumentList.Clear();
            start.ArgumentList.Add("update-ref");
            start.ArgumentList.Add("--stdin");
            start.RedirectStandardInput = true;
            start.Environment["GIT_TRACE"] = "1";
            var git = Process.Start(start)!;
            try
            {
                git.StandardInput.WriteLine($"update {Ref} {scratch.Base}\nprepare");
                git.StandardInput.Flush();
                git.StandardOutput.ReadLineAsync(ct).AsTask().GetAwaiter().GetResult().ShouldBe("prepare: ok");
                File.Exists(path).ShouldBeTrue();
                if (stopping) shutdown.Cancel();
                return git;
            }
            catch
            {
                git.Kill(entireProcessTree: true);
                git.WaitForExit();
                git.Dispose();
                throw;
            }
        }
        var service = new RunnerWorkspaceService(scratch.Clone, scratch.Work, scratch.Origin, Start, TimeSpan.FromMilliseconds(100));
        var command = service.GitAsync(scratch.Clone, shutdown.Token, "-c", "core.longpaths=true", "fetch", "--atomic", "--prune", "origin");
        if (stopping)
            await Should.ThrowAsync<OperationCanceledException>(() => command);
        else
        {
            var failure = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => command);
            failure.Message.ShouldContain("timed out");
            failure.Message.ShouldContain("update-ref", customMessage: "retain the child's partial stderr on timeout");
        }
        if (OperatingSystem.IsLinux()) File.Exists(path).ShouldBeFalse("Git cleans its lock on SIGTERM");
    }
}
