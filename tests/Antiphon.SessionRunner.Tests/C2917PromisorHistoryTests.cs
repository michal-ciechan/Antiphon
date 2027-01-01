using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
public sealed class C2917PromisorHistoryTests
{
    private static void Blobless(C0824SlotScratch scratch)
    {
        Directory.Move(scratch.Clone, Path.Combine(scratch.Root, "full"));
        Git(scratch.Origin, "config", "uploadpack.allowFilter", "true");
        Git(scratch.Origin, "config", "uploadpack.allowAnySHA1InWant", "true");
        Git(scratch.Root, "clone", "--no-local", "--filter=blob:none", scratch.Origin, scratch.Clone);
        Git(scratch.Clone, "config", "gc.writeCommitGraph", "false");
    }

    [Test]
    public async Task A_new_mirror_protects_only_the_runner_partial_clone(CancellationToken ct)
    {
        using var scratch = Create();
        var fullConfig = Path.Combine(scratch.Clone, ".git", "config");
        var before = File.ReadAllText(fullConfig);
        await scratch.Service().MirrorAsync(new(BranchA, scratch.ShaA, "task-aaaaaaaa"), ct);
        File.ReadAllText(fullConfig).ShouldBe(before);

        Git(scratch.Origin, "config", "uploadpack.allowFilter", "true");
        var repo = Path.Combine(scratch.Root, "new");
        var service = new RunnerWorkspaceService(repo, scratch.Work, new Uri(scratch.Origin).AbsoluteUri,
            System.Diagnostics.Process.Start);
        await service.MirrorAsync(new(BranchB, scratch.ShaB, "task-bbbbbbbb"), ct);
        Git(repo, "config", "--local", "gc.pruneExpire").Trim().ShouldBe("never");
        Git(repo, "config", "remote.origin.partialclonefilter").Trim().ShouldBe("blob:none");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Packing_keeps_an_old_local_parent_of_a_fetched_commit(bool automatic, CancellationToken ct)
    {
        using var scratch = Create();
        Blobless(scratch);
        var repo = scratch.Clone;
        // Git 2.47.3 drops this parent only when its ordinary pack is old. A backdated
        // commit or a history obtained entirely from the promisor does not reproduce it.
        var parent = ScratchGit.CommitOnTreeOf(repo, scratch.Base, "local parent", "c2917");
        Git(repo, "update-ref", "refs/heads/topic", parent);
        Git(repo, "push", "origin", "refs/heads/topic");
        Git(repo, "gc");
        var gitDir = Path.Combine(repo, ".git");
        var packs = Path.Combine(gitDir, "objects", "pack");
        var ordinary = Directory.GetFiles(packs, "*.pack")
            .Single(file => !File.Exists(Path.ChangeExtension(file, ".promisor")));
        File.SetLastWriteTimeUtc(ordinary, DateTime.UtcNow.AddDays(-21));

        var child = ScratchGit.CommitOnTreeOf(scratch.Origin, parent, "remote child", "c2917");
        Git(scratch.Origin, "update-ref", "refs/heads/topic", child);
        Git(repo, "fetch", "--atomic", "--prune", "--no-tags", "--no-write-fetch-head",
            "origin", "+refs/heads/*:refs/remotes/origin/*");
        Git(repo, "update-ref", "refs/heads/topic", child);
        const string topic = "refs/remotes/origin/topic";
        Git(repo, "--no-lazy-fetch", "merge-base", "--is-ancestor", parent, topic);
        var before = RunnerRepositoryMaintenance.CountPacks(gitDir);

        if (automatic)
        {
            // Existing volumes must be covered on first use. Ordinary Git run by a
            // delegate does not inherit RunnerGitProcess.DisableAutoMaintenance.
            await scratch.Service().MirrorAsync(new(BranchA, scratch.ShaA, "task-aaaaaaaa"), ct);
            Git(repo, "-c", "gc.autoDetach=false", "-c", "gc.auto=6700", "-c", "gc.autoPackLimit=1", "gc", "--auto");
        }
        else
        {
            // The scheduled pass can run before a mirror has been requested.
            var maintenance = new RunnerRepositoryMaintenance(repo, new RunnerRepositoryActivity(),
                TimeProvider.System, NullLogger.Instance);
            var report = await maintenance.RunAsync(ct, force: true);
            report.Repositories.Single().Outcome.ShouldBe("ran");
        }

        Git(repo, "rev-parse", topic).Trim().ShouldBe(child);
        GitExit(repo, "--no-lazy-fetch", "cat-file", "-e", parent).Exit.ShouldBe(0, "reachable parent disappeared");
        Git(repo, "--no-lazy-fetch", "merge-base", "--is-ancestor", parent, topic);
        RunnerRepositoryMaintenance.CountPacks(gitDir).ShouldBeLessThan(before);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Publication_recovers_one_missing_commit_without_changing_shared_history(int missing, CancellationToken ct)
    {
        using var scratch = Create();
        Blobless(scratch);
        var service = scratch.Service();
        var path = (await service.MirrorAsync(new(BranchA, scratch.ShaA, "task-aaaaaaaa"), ct)).Path;
        // A stopped rebase names a real object available only by id. With two
        // missing commits a broad or lazy fetch would import both.
        var chain = ScratchGit.CommitChain(scratch.Origin, scratch.ShaA, missing, "c2917");
        var original = chain[^1];
        var rebase = Directory.CreateDirectory(Path.Combine(GitDir(path), "rebase-merge"));
        File.WriteAllText(Path.Combine(rebase.FullName, "orig-head"), original + "\n");
        if (missing == 2)
            scratch.Faults.Add(new GitFault((_, args) => args.Contains("log"), "error: Could not read " + original));
        var result = await service.PublishAsync(new(path, BranchA, scratch.ShaA, scratch.ShaA, false), ct);

        scratch.Argv.Count(a => a.Contains("fetch") && a.Contains(original)).ShouldBe(1);
        Git(path, "--no-lazy-fetch", "cat-file", "-t", original).Trim().ShouldBe("commit");
        Git(path, "rev-parse", "--is-shallow-repository").Trim().ShouldBe("false");
        Git(path, "config", "remote.origin.partialclonefilter").Trim().ShouldBe("blob:none");
        Git(path, "rev-parse", "HEAD").Trim().ShouldBe(scratch.ShaA);
        scratch.Argv.Count(a => a.Contains("log")).ShouldBe(2);
        result.Pushed.ShouldBeFalse();
        if (missing == 1)
        {
            result.Refusal.ShouldBe("sequencer_active");
            result.UnpublishedCommits.ShouldBe(new[] { original + " chain 0" });
        }
        else
        {
            GitExit(path, "--no-lazy-fetch", "cat-file", "-e", chain[0]).Exit.ShouldNotBe(0);
            result.Refusal.ShouldNotBeNull().ShouldContain(chain[0]);
            result.UnpublishedCommits.ShouldBeNull();
        }
    }

    [Test]
    public async Task Slot_preserves_the_recovered_unpublished_commit(CancellationToken ct)
    {
        using var scratch = Create();
        Blobless(scratch);
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var original = ScratchGit.CommitOnTreeOf(scratch.Origin, scratch.ShaA, "put aside", "c2917");
        File.WriteAllText(Path.Combine(GitDir(lease.Path), "ORIG_HEAD"), original + "\n");
        var result = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA, TaskSettled: true), ct);
        result.Outcome.ShouldBe("quarantined", result.Detail);
        var entry = pool.Ledger().QuarantinedDirectories.Single();
        entry.Error.ShouldContain("commit " + original + " is not on origin");
        scratch.Argv.Count(a => a.Contains("fetch") && a.Contains(original)).ShouldBe(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_a_local_missing_object_diagnostic_allows_one_attempt(bool local, CancellationToken ct)
    {
        using var scratch = Create();
        Blobless(scratch);
        var service = scratch.Service();
        var path = (await service.MirrorAsync(new(BranchA, scratch.ShaA, "task-aaaaaaaa"), ct)).Path;
        var tip = ScratchGit.CommitEmpty(path, "keep local");
        var absent = new string('a', 40);
        var error = (local ? "" : "remote: ") + "error: Could not read " + absent;
        scratch.Faults.Add(new GitFault((_, args) => args.Contains("log"), error));
        var result = await service.PublishAsync(new(path, BranchA, scratch.ShaA, scratch.ShaA, false), ct);
        result.Pushed.ShouldBeFalse();
        result.UnpublishedCommits.ShouldBeNull();
        if (local) result.Refusal.ShouldNotBeNull().ShouldContain(absent);
        else result.Refusal.ShouldBe("inspection_unavailable");
        scratch.Argv.Count(a => a.Contains("fetch") && a.Contains(absent)).ShouldBe(local ? 1 : 0);
        Git(path, "rev-parse", "HEAD").Trim().ShouldBe(tip);
    }
}
