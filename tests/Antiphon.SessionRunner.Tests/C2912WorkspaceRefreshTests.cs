using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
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


    private static GitFault UnrelatedRefFailure(int count) =>
        new((_, args) => args.Contains("--atomic"), "error: cannot update an unrelated ref", count);

    [Test]
    public async Task C2923_Refs_only_live_heads_can_release_and_reuse_the_slot(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var release = Settled(lease, TaskA);
        var tip = ScratchGit.CommitEmpty(lease.Path, "on the task branch");
        // Publish without updating the runner's tracking ref. Even the released tip
        // must be proved through the two live exclusions.
        Git(scratch.Origin, "fetch", scratch.Clone, tip + ":refs/heads/" + BranchA);
        ScratchGit.RefSha(scratch.Clone, "refs/remotes/origin/" + BranchA).ShouldBe(scratch.ShaA);
        scratch.Faults.Add(UnrelatedRefFailure(2));
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        scratch.Argv.Clear();
        var result = await pool.ReleaseAsync(release, ct);
        Heartbeat(pool).Degraded.ShouldBeTrue();
        if (!OperatingSystem.IsLinux())
        {
            result.Outcome.ShouldBe("deferred");
            return;
        }
        result.Outcome.ShouldBe("released", result.Detail);
        scratch.Argv.Single(a => a.Contains("ls-remote")).TakeLast(5).ToArray()
            .ShouldBe(new[] { "ls-remote", "--refs", "origin", "refs/heads/" + BranchA, "refs/heads/main" });
        scratch.Argv.Single(a => a.Contains("rev-list")).ShouldNotContain("--remotes=origin");
        ScratchGit.Head(lease.Path).ShouldBe(scratch.Base);
        (await pool.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldBe(lease.Path);
    }

    [Test]
    [Arguments("deleted")]
    [Arguments("rewound")]
    [Arguments("published advanced")]
    [Arguments("private reflog")]
    [Arguments("failed walk")]
    [Arguments("other origin")]
    [Arguments("duplicate")]
    [Arguments("wrong name")]
    [Arguments("short id")]
    [NativeLinuxOnly("CARD-2943: the narrow refresh of one task branch runs only on Linux")]
    public async Task C2923_Refs_incomplete_proof_defers_instead_of_discarding_or_condemning_work(string cause, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 0));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var release = Settled(lease, TaskA);
        scratch.Faults.Add(UnrelatedRefFailure(2));
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        var task = "refs/heads/" + BranchA;
        var taskLine = scratch.ShaA + "\t" + task + "\n";
        var publishedLine = scratch.Base + "\trefs/heads/main\n";
        switch (cause)
        {
            case "deleted":
                Git(scratch.Origin, "update-ref", "-d", task);
                break;
            case "rewound":
                Git(scratch.Origin, "update-ref", task, scratch.Base);
                break;
            case "published advanced":
                ScratchGit.CommitEmpty(scratch.Origin, "new main");
                break;
            case "private reflog":
                var only = ScratchGit.CommitOnTreeOf(lease.Path, scratch.ShaA, "keep", "c2923");
                File.AppendAllText(Path.Combine(GitDir(lease.Path), "logs", "HEAD"),
                    only + " " + scratch.ShaA + " c2923 <c2923@localhost> 1700000000 +0000\treset\n");
                Git(scratch.Clone, "update-ref", "refs/remotes/origin/stale", only);
                break;
            case "failed walk":
                scratch.Faults.Add(new GitFault((_, args) => args.Contains("rev-list"), "failed walk"));
                break;
            case "other origin":
                var fork = Path.Combine(scratch.Root, "fork");
                Git(scratch.Root, "clone", "--bare", scratch.Origin, fork);
                ScratchGit.SetRemoteUrl(scratch.Clone, fork);
                break;
            default:
                var reply = cause switch
                {
                    "duplicate" => taskLine + taskLine,
                    "wrong name" => taskLine.Replace(BranchA, BranchB),
                    _ => taskLine[1..],
                };
                scratch.Faults.Add(new GitFault((_, args) => args.Contains("ls-remote"), "", exitCode: 0)
                    { Stdout = publishedLine + reply });
                break;
        }
        scratch.Argv.Clear();
        var answer = await pool.ReleaseAsync(release, ct);
        answer.Outcome.ShouldBe("deferred", answer.Detail);
        answer.Detail.ShouldNotBeNull().ShouldContain("ls-remote");
        if (cause != "other origin") scratch.Argv.Count(a => a.Contains("ls-remote")).ShouldBe(1);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        pool.Ledger().Slot(lease.SlotId)!.ReleaseRequested.ShouldBeTrue();
        ScratchGit.Head(lease.Path).ShouldBe(scratch.ShaA);
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: the narrow refresh of one task branch runs only on Linux")]
    public async Task C2923_Refs_recheck_needs_a_fresh_answer_and_one_complete_walk(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 0));
        await QuarantineAsync(scratch, pool, ct);
        scratch.Faults.Add(UnrelatedRefFailure(5));
        await pool.MaintainAsync(ct);
        var held = pool.Ledger().QuarantinedDirectories.Single();
        var task = "refs/heads/" + BranchA;
        Git(scratch.Origin, "update-ref", task, scratch.Base);
        scratch.Clock.Advance(TimeSpan.FromMinutes(16));
        await pool.MaintainAsync(ct);
        Directory.Exists(held.Path).ShouldBeTrue();
        scratch.Argv.Count(a => a.Contains("ls-remote")).ShouldBe(1);

        Git(scratch.Origin, "update-ref", task, scratch.ShaA);
        scratch.Argv.Clear();
        scratch.Clock.Advance(TimeSpan.FromMinutes(16));
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.Single().Disposition.ShouldBe("Pushed");
        Directory.Exists(held.Path).ShouldBeFalse();
        scratch.Argv.Count(a => a.Contains("ls-remote")).ShouldBe(1);
        scratch.Argv.Single(a => a.Contains("rev-list")).ShouldNotContain("--remotes=origin");
        scratch.Argv.Count(a => a.Contains("status")).ShouldBe(1);
    }

    [Test]
    [Arguments("saved")]
    [Arguments("lookup timeout")]
    [Arguments("cancel")]
    [NativeLinuxOnly("CARD-2943: the narrow refresh of one task branch runs only on Linux")]
    public async Task C2923_Refs_fetch_timeout_leaves_time_for_one_lookup(string result, CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        using var pool = scratch.Pool(service: service);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lookups = 0;
        service.GitCallForTest = args =>
        {
            if (args.Contains("--atomic"))
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "git fetch timed out.", 409);
            if (!args.Contains("ls-remote")) return;
            lookups++;
            if (result == "cancel") stop.Cancel();
            if (result == "lookup timeout")
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "git ls-remote timed out.", 409);
        };
        var release = pool.ReleaseAsync(Settled(lease, TaskA), stop.Token);
        if (result == "cancel")
            await Should.ThrowAsync<OperationCanceledException>(() => release);
        else
        {
            var answer = await release;
            answer.Outcome.ShouldBe(result == "saved" ? "released" : "deferred", answer.Detail);
            if (result == "lookup timeout")
            {
                answer.Detail.ShouldNotBeNull().ShouldContain("ls-remote");
                answer.Detail.ShouldContain("4s");
            }
            Heartbeat(pool).Degraded.ShouldBeFalse("the first timeout is recorded without degrading the pool");
            var warning = pool.Ledger().LastOriginFailure.ShouldNotBeNull().Detail;
            warning.ShouldContain("fetch");
            warning.ShouldContain("11s");
        }
        lookups.ShouldBe(1);
    }

    // These outage cases deny both Git transports. Keep the old full-fetch fault count.
    private static void OriginOutage(C0824SlotScratch scratch, int count)
    {
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("--atomic"), "fatal: origin unavailable", count));
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("ls-remote"), "fatal: origin unavailable", count));
    }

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
        // C is fully local, but its own fetch must still succeed.
        ScratchGit.SetRemoteUrl(scratch.Clone, Path.Combine(scratch.Root, "offline"));
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => restarted.LeaseAsync(scratch.RequestC(), ct)))
            .Message.ShouldContain("Mirror fetch failed");
        JsonSerializer.Serialize(restarted.Ledger()).ShouldBe(JsonSerializer.Serialize(state));
        ScratchGit.SetRemoteUrl(scratch.Clone, scratch.Origin);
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
        OriginOutage(scratch, 1);
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        Heartbeat(pool).Degraded.ShouldBeFalse();
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        Heartbeat(pool).OriginFailure.ShouldNotBeNull().ShouldContain("origin unavailable");
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("released");
        Heartbeat(pool).Degraded.ShouldBeFalse();
    }

    [Test]
    public async Task Blobless_refresh_then_offline_lease_preserves_the_free_slot_until_origin_returns(CancellationToken ct)
    {
        using var scratch = Create();
        Directory.Move(scratch.Clone, Path.Combine(scratch.Root, "unused-full-clone"));
        Git(scratch.Origin, "config", "uploadpack.allowFilter", "true");
        Git(scratch.Root, "clone", "--no-local", "--filter=blob:none", scratch.Origin, scratch.Clone);
        Git(scratch.Clone, "config", "remote.origin.promisor").Trim().ShouldBe("true");
        Git(scratch.Clone, "config", "remote.origin.partialclonefilter").Trim().ShouldBe("blob:none");
        using var pool = scratch.Pool();
        var free = await pool.LeaseAsync(scratch.RequestA(), ct);
        ScratchGit.CheckoutBranch(scratch.Origin, BranchB);
        Plant(scratch.Origin, "new.txt", "only on origin");
        var tip = ScratchGit.CommitPath(scratch.Origin, "new.txt", "new file", "c2912");
        var blob = Git(scratch.Origin, "rev-parse", tip + ":new.txt").Trim();
        (await pool.ReleaseAsync(Settled(free, TaskA), ct)).Outcome.ShouldBe("released");
        Git(scratch.Clone, "rev-parse", "refs/remotes/origin/" + BranchB).Trim().ShouldBe(tip);
        Git(scratch.Clone, "rev-list", "--objects", "--missing=print", tip).ShouldContain("?" + blob);

        var request = scratch.RequestB() with { Sha = tip };
        var ledger = JsonSerializer.Serialize(pool.Ledger());
        var files = Tree(free.Path);
        Git(scratch.Clone, "config", "remote.origin.url", Path.Combine(scratch.Root, "offline"));
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct));
        refusal.Message.ShouldContain("Mirror fetch failed");
        JsonSerializer.Serialize(pool.Ledger()).ShouldBe(ledger);
        Tree(free.Path).ShouldBe(files);

        Git(scratch.Clone, "config", "remote.origin.url", scratch.Origin);
        var lease = await pool.LeaseAsync(request, ct);
        lease.Path.ShouldBe(free.Path);
        lease.Generation.ShouldBe(free.Generation + 1);
        Git(lease.Path, "rev-parse", "HEAD").Trim().ShouldBe(tip);
        File.ReadAllText(Path.Combine(lease.Path, "new.txt")).ShouldBe("only on origin");
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    [Test]
    public async Task Degraded_pool_fetches_only_the_task_branch_and_rejects_its_old_tip(CancellationToken ct)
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
        var request = scratch.RequestB();
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldContain("Fetched tip");
        pool.Ledger().Slots.ShouldHaveSingleItem().ReleaseRequested.ShouldBeTrue();

        scratch.Argv.Clear();
        var lease = await pool.LeaseAsync(request with { Sha = tip }, ct);
        ScratchGit.Head(lease.Path).ShouldBe(tip);
        scratch.Argv.Single(args => args.Contains("fetch")).ShouldContain($"+refs/heads/{BranchB}:refs/remotes/origin/{BranchB}");
        Heartbeat(pool).Degraded.ShouldBeTrue("a narrow fetch cannot clear the full refresh warning");
        File.ReadAllText(path).ShouldBe("reserved");
        pool.Ledger().Slot(pending.SlotId)!.ReleaseRequested.ShouldBeTrue();
    }

    [Test]
    [Arguments("lease")]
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
            OriginOutage(scratch, 2);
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
        var pause = cut == "release timeout" ? "exec sleep 30\n" : "";
        Plant(scratch.Origin, ".git/cut.sh", "\"$@\" | head -c 60000\n" + pause);
        Git(scratch.Clone, "config", "remote.origin.uploadpack", "git -c 'uploadpack.packObjectsHook=sh ./cut.sh' upload-pack");

        if (cut is "release" or "release timeout")
        {
            scratch.Faults.Add(new GitFault((_, args) => args.Contains("ls-remote"), "fatal: offline"));
            var result = await pool.ReleaseAsync(release, ct);
            result.Outcome.ShouldBe("deferred", result.Detail);
            if (cut == "release timeout") result.Detail.ShouldNotBeNull().ShouldContain("timeout");
        }
        else
        {
            var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct));
            refusal.Message.ShouldContain("Mirror fetch failed");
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
    public async Task Lease_after_failed_quarantine_recheck_does_not_retry_or_clear_the_warning(CancellationToken ct)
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
        OriginOutage(scratch, 2);
        scratch.Clock.Advance(TimeSpan.FromMinutes(16));
        await executor.MaintainAsync(ct);
        pool.Ledger().Slots.ShouldAllBe(s => !s.ReleaseRequested);
        Heartbeat(pool).Reason.ShouldBe("origin_refresh");
        scratch.Argv.Clear();
        await executor.PrepareMirrorAsync(TaskB, ct);
        var lease = await pool.LeaseAsync(scratch.RequestB(), ct);
        scratch.Argv.Single(args => args.Contains("fetch")).ShouldContain($"+refs/heads/{BranchB}:refs/remotes/origin/{BranchB}");
        Heartbeat(pool).Reason.ShouldBe("origin_refresh");
        ScratchGit.Head(lease.Path).ShouldBe(scratch.ShaB);
        scratch.Clock.Advance(TimeSpan.FromMinutes(16));
        await executor.MaintainAsync(ct);
        Heartbeat(pool).Degraded.ShouldBeFalse();
    }

    [Test]
    public async Task Repeated_failed_rechecks_allow_task_fetches_but_do_not_bypass_the_disk_floor(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 0));
        await QuarantineAsync(scratch, pool, ct);
        OriginOutage(scratch, int.MaxValue);
        for (var day = 1; day <= 3; day++)
        {
            scratch.Clock.Advance(TimeSpan.FromDays(1));
            await pool.MaintainAsync(ct);
            var entry = pool.Ledger().QuarantinedDirectories.Single();
            entry.IsOpen.ShouldBeTrue();
            entry.Outcome.ShouldBe(OperatingSystem.IsLinux() ? "automatic: origin_unavailable" : "automatic: protected_removal_unsupported");
            scratch.Argv.Clear();
            var request = scratch.Extra(day);
            var lease = await pool.LeaseAsync(request, ct);
            scratch.Argv.Single(args => args.Contains("fetch")).ShouldContain($"+refs/heads/{request.Branch}:refs/remotes/origin/{request.Branch}");
            Heartbeat(pool).Degraded.ShouldBe(OperatingSystem.IsLinux() && day > 1);
            ScratchGit.Head(lease.Path).ShouldBe(request.Sha);
            ScratchGit.HeadRef(lease.Path).ShouldBe("refs/heads/" + request.Branch);
            Git(lease.Path, "status", "--porcelain").ShouldBeEmpty();
        }
        scratch.Disk.Free = 1;
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestB(), ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
    }

    [Test]
    public async Task Pending_releases_hold_only_their_own_slots_until_one_healthy_sweep(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var pending = await scratch.LeaseExtras(pool, 4);
        OriginOutage(scratch, 4);
        for (var i = 0; i < pending.Count; i++)
            (await pool.ReleaseAsync(Settled(pending[i], ExtraTask(i + 1)), ct)).Outcome.ShouldBe("deferred");
        var active = await scratch.LeaseExtras(pool, 2, first: 5);
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.Extra(7), ct)))
            .Message.ShouldContain(WorkspaceSlotCodes.OverflowCap);
        Heartbeat(pool).Degraded.ShouldBeTrue();
        await pool.MaintainAsync(ct);
        var state = pool.Ledger();
        foreach (var slot in pending) state.Slot(slot.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
        foreach (var slot in active) state.Slot(slot.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Leased);
        state.QuarantinedDirectories.ShouldBeEmpty();
        Heartbeat(pool).Degraded.ShouldBeFalse();
    }

    [Test]
    public async Task Retry_releases_pushed_work_but_preserves_unpublished_work(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        Plant(a.Path, "a.txt", "published later");
        var publish = ScratchGit.CommitPath(a.Path, "a.txt", "publish later", "c2912");
        Plant(b.Path, "b.txt", "only copy");
        var keep = ScratchGit.CommitPath(b.Path, "b.txt", "unpublished", "c2912");
        ScratchGit.SetRemoteUrl(scratch.Clone, Path.Combine(scratch.Root, "offline"));
        GitExit(a.Path, "push", "origin", BranchA).Exit.ShouldNotBe(0);
        (await pool.ReleaseAsync(Settled(a, TaskA), ct)).Outcome.ShouldBe("deferred");
        (await pool.ReleaseAsync(Settled(b, TaskB), ct)).Outcome.ShouldBe("deferred");
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.LeaseAsync(scratch.RequestC() with { Branch = BranchB }, ct))).Message.ShouldContain(WorkspaceSlotCodes.BranchCheckedOut);

        ScratchGit.SetRemoteUrl(scratch.Clone, scratch.Origin);
        Git(a.Path, "push", "origin", BranchA);
        await pool.MaintainAsync(ct);
        ScratchGit.RefSha(scratch.Origin, "refs/heads/" + BranchA).ShouldBe(publish);
        pool.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
        var held = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        held.Path.ShouldBe(b.Path);
        held.Reason.ShouldBe("unpushed");
        ScratchGit.Head(b.Path).ShouldBe(keep);
        File.ReadAllText(Path.Combine(b.Path, "b.txt")).ShouldBe("only copy");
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
        OriginOutage(scratch, 3);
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
    [NativeLinuxOnly("Linux-only by construction: signals helpers by their /proc identity")]
    public async Task Unrelated_git_survives_helper_cleanup_and_holds_off_lock_recovery(CancellationToken ct)
    {
        using var scratch = Create();
        var probe = new ProcWorkspaceSlotProcessProbe();
        var observer = new Observer
        {
            Inspect = root => Observer.Clear with { Holders = probe.Scan(root, ct).Holders },
        };
        using var pool = scratch.Pool(processes: observer);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var path = BlockFetch(scratch, 11);
        using var bystander = Process.Start(new ProcessStartInfo("git", "cat-file --batch-check")
        {
            WorkingDirectory = scratch.Clone, RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        try
        {
            bystander.StandardInput.Write("HEAD\n");
            (await bystander.StandardOutput.ReadLineAsync(ct)).ShouldNotBeNull().ShouldContain(scratch.Base);
            var identity = LinuxProcessIdentity.TryRead(bystander.Id).ShouldNotBeNull();
            RunnerGitProcess.StopFetchHelpers([
                (bystander.Id, identity with { StartTicks = identity.StartTicks + 1 }),
                (bystander.Id, identity with { BootId = Guid.NewGuid().ToString() }),
            ]);
            var result = await pool.ReleaseAsync(Settled(lease, TaskA), ct);
            result.Outcome.ShouldBe("deferred");
            result.Detail.ShouldNotBeNull().ShouldContain("Git active");
            File.ReadAllText(path).ShouldBe("reserved");
            bystander.HasExited.ShouldBeFalse();
        }
        finally
        {
            bystander.StandardInput.Close();
            await bystander.WaitForExitAsync(CancellationToken.None);
        }
        await pool.MaintainAsync(ct);
        File.Exists(path).ShouldBeFalse();
        pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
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
            // The connection ends only when the last process holding it is gone. Linux closes it, Windows resets it.
            try { while (await stream.ReadAsync(new byte[4096], deadline.Token) != 0) { } }
            catch (IOException reset) when (OperatingSystem.IsWindows()
                && reset.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset }) { }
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
        (int Pid, DateTime Started) child = default;
        Process? Start(ProcessStartInfo start)
        {
            start.ArgumentList.Clear();
            start.ArgumentList.Add("update-ref");
            start.ArgumentList.Add("--stdin");
            start.RedirectStandardInput = true;
            start.Environment["GIT_TRACE"] = "1";
            var git = Process.Start(start)!;
            child = (git.Id, git.StartTime);
            try
            {
                // Git reads commands that end in one LF; WriteLine would send "prepare\r" on Windows.
                git.StandardInput.Write($"update {Ref} {scratch.Base}\nprepare\n");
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
        IsRunning(child).ShouldBeFalse("the stopped Git must not go on with its transaction");
        if (OperatingSystem.IsLinux()) File.Exists(path).ShouldBeFalse("Git cleans its lock on SIGTERM");
        // CARD-2938: Windows has no SIGTERM, the runner kills Git and its lock stays behind. This is what happens today,
        // not what should; when the product cleans up there as well, this line fails and both systems get the strict one.
        else if (OperatingSystem.IsWindows()) File.Exists(path).ShouldBeTrue("CARD-2938 is repaired: expect no lock on Windows too");

        static bool IsRunning((int Pid, DateTime Started) child)
        {
            try
            {
                using var process = Process.GetProcessById(child.Pid);
                return !process.HasExited && process.StartTime == child.Started;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        }
    }
}
