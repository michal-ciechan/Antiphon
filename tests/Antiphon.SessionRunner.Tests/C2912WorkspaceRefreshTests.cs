using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
            Heartbeat(pool).Degraded.ShouldBeFalse("no proof of age on this platform");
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
            var provedOld = OperatingSystem.IsLinux() && cause is "held" or "incomplete" or "unprivileged" or "git" or "worktree git";
            Heartbeat(pool).Degraded.ShouldBe(provedOld);
            if (!provedOld)
            {
                (await pool.ReleaseAsync(Settled(lease, TaskA), ct)).Outcome.ShouldBe("deferred");
                Heartbeat(pool).Degraded.ShouldBeTrue("second consecutive failure");
            }
            Heartbeat(pool).OriginFailure.ShouldNotBeNull().ShouldContain("pending.lock");
            await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct));
            var other = await pool.LeaseAsync(scratch.RequestB(), ct);
            other.Path.ShouldNotBe(lease.Path);
            File.ReadAllText(path).ShouldBe("reserved");
        }
        File.Delete(path);
        await pool.MaintainAsync(ct);
        Heartbeat(pool).Degraded.ShouldBeFalse();
        pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        (await pool.LeaseAsync(scratch.RequestC(), ct)).Path.ShouldBe(lease.Path);
    }

    [Test]
    public async Task Two_network_failures_hold_pending_releases_across_restart_then_recheck_dirt(CancellationToken ct)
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
    public async Task Consecutive_failures_count_even_when_the_diagnostic_changes(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var release = Settled(lease, TaskA);
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: Could not resolve host: example.invalid"));
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: origin unavailable"));
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        Heartbeat(pool).Degraded.ShouldBeFalse();
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        Heartbeat(pool).OriginFailure.ShouldNotBeNull().ShouldContain("origin unavailable");
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("released");
        Heartbeat(pool).Degraded.ShouldBeFalse();
    }

    [Test]
    public async Task Local_start_commit_covers_an_outage_but_never_overrides_a_fetched_mismatch(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var request = scratch.RequestB() with { Sha = scratch.Base };
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldContain("Fetched tip");
        pool.Ledger().Slots.ShouldBeEmpty();
        ScratchGit.SetRemoteUrl(scratch.Clone, Path.Combine(scratch.Root, "offline"));
        var lease = await pool.LeaseAsync(scratch.RequestB(), ct);
        ScratchGit.Head(lease.Path).ShouldBe(scratch.ShaB);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unrelated_lock_still_allows_fetch_of_a_missing_task_commit(bool beforeTransfer, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var pending = await pool.LeaseAsync(scratch.RequestA(), ct);
        var path = BlockFetch(scratch, 1);
        for (var attempt = 0; attempt < 2; attempt++)
            (await pool.ReleaseAsync(Settled(pending, TaskA), ct)).Outcome.ShouldBe("deferred");
        Heartbeat(pool).Degraded.ShouldBeTrue();
        ScratchGit.CheckoutBranch(scratch.Origin, BranchB);
        var tip = ScratchGit.CommitEmpty(scratch.Origin, "new task commit");
        // A real ref transaction failure leaves its transferred objects in the clone.
        // Also cover failure before transfer, when only the single-ref fetch can supply the SHA.
        if (beforeTransfer)
            scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: could not refresh all heads"));
        scratch.Argv.Clear();
        var lease = await pool.LeaseAsync(scratch.RequestB() with { Sha = tip }, ct);
        ScratchGit.Head(lease.Path).ShouldBe(tip);
        scratch.Argv.Count(args => args.Contains("--atomic")).ShouldBe(1);
        scratch.Argv.Count(args => args.Contains("fetch") && !args.Contains("--atomic")).ShouldBe(beforeTransfer ? 1 : 0);
        Heartbeat(pool).Degraded.ShouldBeTrue("a narrow fetch cannot clear the full refresh warning");
        File.ReadAllText(path).ShouldBe("reserved");
        pool.Ledger().Slot(pending.SlotId)!.ReleaseRequested.ShouldBeTrue();
    }

    [Test]
    [Arguments("lease")]
    [Arguments("lease timeout")]
    [Arguments("degraded lease")]
    [Arguments("release")]
    [Arguments("release timeout")]
    public async Task Interrupted_pack_keeps_the_free_slot_for_the_same_request(string cut, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var pending = await pool.LeaseAsync(scratch.RequestA(), ct);
        var free = await pool.LeaseAsync(scratch.RequestC(), ct);
        (await pool.ReleaseAsync(Settled(free, TaskC), ct)).Outcome.ShouldBe("released");
        var release = Settled(pending, TaskA);
        if (cut == "degraded lease")
        {
            scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: offline", 2));
            for (var i = 0; i < 2; i++)
                (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
            Heartbeat(pool).Degraded.ShouldBeTrue();
        }

        // A small pack is unpacked directly into loose objects, commit first.
        ScratchGit.CheckoutBranch(scratch.Origin, BranchB);
        var random = new Random(2912);
        string[] files = ["one.bin", "two.bin", "three.bin"];
        foreach (var file in files)
        {
            var bytes = new byte[40_000];
            random.NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(scratch.Origin, file), bytes);
        }
        var tip = ScratchGit.CommitPath(scratch.Origin, "*", "large blobs", "c2912");
        var request = scratch.RequestB() with { Sha = tip };
        var pause = cut is "release timeout" or "lease timeout" ? "exec sleep 30\n" : "";
        Plant(scratch.Origin, ".git/cut.sh", "\"$@\" | head -c 60000\n" + pause);
        Git(scratch.Clone, "config", "remote.origin.uploadpack", "git -c 'uploadpack.packObjectsHook=sh ./cut.sh' upload-pack");

        if (cut is "release" or "release timeout")
        {
            var result = await pool.ReleaseAsync(release, ct);
            result.Outcome.ShouldBe("deferred", result.Detail);
            if (cut == "release timeout") result.Detail.ShouldNotBeNull().ShouldContain("timeout");
        }
        else
        {
            var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct));
            refusal.Message.ShouldContain(cut == "lease timeout" ? "Mirror fetch timed out" : "Mirror fetch failed");
        }
        Git(scratch.Clone, "rev-parse", "--verify", tip + "^{commit}").Trim().ShouldBe(tip);
        files.Any(file => GitExit(scratch.Clone, "cat-file", "-e", tip + ":" + file).Exit != 0).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        pool.Ledger().Slot(free.SlotId)!.LeaseGeneration.ShouldBe(free.Generation);

        Plant(scratch.Origin, ".git/cut.sh", "exec \"$@\"\n");
        var lease = await pool.LeaseAsync(request, ct);
        lease.Path.ShouldBe(free.Path);
        ScratchGit.Head(lease.Path).ShouldBe(tip);
        foreach (var file in files)
            File.ReadAllBytes(Path.Combine(lease.Path, file)).ShouldBe(File.ReadAllBytes(Path.Combine(scratch.Origin, file)));
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    [Test]
    public async Task Concurrent_worktree_fetch_wins_ref_race_without_degrading_pool(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(scratch.Origin, "advance", "new remote tip");
        var tip = ScratchGit.CommitPath(scratch.Origin, "advance", "advance", "c2912");

        // The client has chosen the expected old tip when upload-pack starts packing.
        // Fetch in the linked worktree before delivering that pack to the pool.
        Plant(scratch.Origin, ".git/race.sh", """
            (unset GIT_DIR GIT_CONFIG_PARAMETERS
             git -C ../../work/worktrees/ws-01 fetch --upload-pack=git-upload-pack --no-write-fetch-head origin main </dev/null >&2) || exit 1
            exec "$@"
            """.ReplaceLineEndings("\n"));
        Git(scratch.Clone, "config", "remote.origin.uploadpack", "git -c 'uploadpack.packObjectsHook=sh ./race.sh' upload-pack");
        var result = await pool.ReleaseAsync(Settled(lease, TaskA), ct);
        result.Outcome.ShouldBe("deferred", result.Detail);
        result.Detail.ShouldNotBeNull().ShouldContain($"is at {tip} but expected {scratch.Base}", customMessage: result.Detail);
        File.Exists(Path.Combine(scratch.Clone, ".git/refs/remotes/origin/main.lock")).ShouldBeFalse();
        Heartbeat(pool).Degraded.ShouldBeFalse();
        (await pool.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldNotBe(lease.Path);
        (await pool.ReleaseAsync(Settled(lease, TaskA), ct)).Outcome.ShouldBe("released");
    }

    private static async Task QuarantineAsync(C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, CancellationToken ct)
    {
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Processes.Holders = path => path == lease.Path ? [new(4242, "sleep", "cwd")] : [];
        (await pool.ReleaseAsync(Settled(lease, TaskA), ct)).Outcome.ShouldBe("quarantined");
        scratch.Processes.Holders = _ => [];
        pool.Ledger().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Free);
    }

    [Test]
    public async Task Lease_retries_a_failed_quarantine_recheck_without_pending_release(CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 0), service: service);
        var executor = new RunnerWorkspaceSlotExecutor(() => service, "runner-a", null, scratch.Clock);
        await QuarantineAsync(scratch, pool, ct);
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"),
            "error: cannot lock ref 'refs/remotes/origin/main': is at X but expected Y"));
        await executor.MaintainAsync(ct);
        Heartbeat(pool).Degraded.ShouldBeFalse();
        if (!OperatingSystem.IsLinux())
        {
            pool.Ledger().QuarantinedDirectories.Single().Outcome.ShouldBe("automatic: protected_removal_unsupported");
            return;
        }
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: origin unavailable", remaining: 2));
        scratch.Clock.Advance(TimeSpan.FromMinutes(16));
        await executor.MaintainAsync(ct);
        pool.Ledger().Slots.ShouldAllBe(s => !s.ReleaseRequested);
        Heartbeat(pool).Reason.ShouldBe("origin_refresh");
        scratch.Argv.Clear();
        await executor.PrepareMirrorAsync(TaskB, ct);
        var lease = await pool.LeaseAsync(scratch.RequestB(), ct);
        scratch.Argv.Count(args => args.Contains("--atomic")).ShouldBe(1);
        Heartbeat(pool).Degraded.ShouldBeFalse();
        ScratchGit.Head(lease.Path).ShouldBe(scratch.ShaB);
    }

    [Test]
    public async Task Two_weeks_of_origin_unavailable_rechecks_still_lease_clean_local_commits(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 0), capacity: 14);
        await QuarantineAsync(scratch, pool, ct);
        var offline = new GitFault((_, args) => args.Contains("fetch"), "fatal: Could not resolve host: example.invalid", int.MaxValue);
        scratch.Faults.Add(offline);
        for (var day = 1; day <= 14; day++)
        {
            scratch.Clock.Advance(TimeSpan.FromDays(1));
            await pool.MaintainAsync(ct);
            var entry = pool.Ledger().QuarantinedDirectories.Single();
            entry.IsOpen.ShouldBeTrue();
            entry.Outcome.ShouldBe(OperatingSystem.IsLinux() ? "automatic: origin_unavailable" : "automatic: protected_removal_unsupported");
            var before = offline.Hits;
            var degraded = Heartbeat(pool).Degraded;
            var request = scratch.Extra(day); // The object is local, the new task branch isn't.
            var lease = await pool.LeaseAsync(request, ct);
            if (OperatingSystem.IsLinux())
            {
                degraded.ShouldBe(day > 1);
                (offline.Hits - before).ShouldBe(degraded ? 1 : 0);
            }
            ScratchGit.Head(lease.Path).ShouldBe(request.Sha);
            ScratchGit.HeadRef(lease.Path).ShouldBe("refs/heads/" + request.Branch);
            Git(lease.Path, "status", "--porcelain").ShouldBeEmpty();
        }
        var missing = scratch.RequestB() with { Sha = new string('1', 40) };
        await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(missing, ct));
        pool.Ledger().Slots.Count.ShouldBe(14);
        scratch.Disk.Free = 1;
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
    }

    [Test]
    public async Task Origin_warning_does_not_grant_custody_of_a_dirty_free_slot(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(s => s.MaxQuarantinedDirectories = 0));
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        (await pool.ReleaseAsync(Settled(a, TaskA), ct)).Outcome.ShouldBe("released");
        Plant(a.Path, "only-copy", "keep");
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: origin unavailable", 3));
        for (var i = 0; i < 2; i++)
            (await pool.ReleaseAsync(Settled(b, TaskB), ct)).Outcome.ShouldBe("deferred");
        Heartbeat(pool).Degraded.ShouldBeTrue();
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestC(), ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Reason.ShouldBe("dirty");
        File.ReadAllText(Path.Combine(a.Path, "only-copy")).ShouldBe("keep");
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
    public async Task Timed_out_fetch_stops_http_helpers_while_origin_is_still_silent(CancellationToken ct)
    {
        using var scratch = Create();
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        var url = $"http://{origin.LocalEndpoint}/repo";
        ScratchGit.SetRemoteUrl(scratch.Clone, url);
        using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ready.CancelAfter(TimeSpan.FromSeconds(10));
        TcpClient? client = null;
        var helpers = new Dictionary<int, string>();
        Process? Start(ProcessStartInfo start)
        {
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(scratch.Root, "empty.gitconfig");
            start.Environment["NO_PROXY"] = "127.0.0.1";
            var git = Process.Start(start)!;
            try
            {
                // Start the short Git deadline only after the real HTTP helper sent its request.
                client = origin.AcceptTcpClientAsync(ready.Token).AsTask().GetAwaiter().GetResult();
                client.GetStream().ReadAsync(new byte[1], ready.Token).AsTask().GetAwaiter().GetResult().ShouldBe(1);
                if (OperatingSystem.IsLinux())
                {
                    var scan = new ProcWorkspaceSlotProcessProbe().Scan(scratch.Clone, ready.Token);
                    foreach (var holder in scan.Holders.Where(h => h.Pid != git.Id && h.Kind == "cwd"))
                        helpers[holder.Pid] = LinuxProcessIdentity.TryRead(holder.Pid)!.ToJournalIdentity();
                    helpers.ShouldNotBeEmpty();
                }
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
        var service = new RunnerWorkspaceService(scratch.Clone, scratch.Work, url, Start, TimeSpan.FromMilliseconds(100));
        try
        {
            var failure = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
                service.GitAsync(scratch.Clone, ct, "fetch", "--atomic", "--prune", "origin"));
            failure.Message.ShouldContain("timed out");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            while (!deadline.IsCancellationRequested && helpers.Any(h =>
                       LinuxProcessIdentity.ObserveJournal(h.Key, h.Value) == LinuxChildState.Alive))
                await Task.Delay(10, ct);
            foreach (var (pid, identity) in helpers)
                LinuxProcessIdentity.ObserveJournal(pid, identity).ShouldBe(LinuxChildState.Dead);
            var stream = client!.GetStream();
            while (await stream.ReadAsync(new byte[4096], deadline.Token) != 0) { }
        }
        finally
        {
            client?.Dispose();
            foreach (var (pid, identity) in helpers)
            {
                using var signal = LinuxProcessSignal.Bind(pid);
                if (LinuxProcessIdentity.ObserveJournal(pid, identity) == LinuxChildState.Alive) signal?.Send();
            }
        }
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
