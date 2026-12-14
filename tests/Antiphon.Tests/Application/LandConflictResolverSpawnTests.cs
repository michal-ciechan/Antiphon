using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.DelegationWorktreeTests;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2448 D-1..D-3 (V-3, R-4, R-5): a land-spawned Merge child is a Worktree on the owner's stored
/// runner, starts at the goal's start SHA, and carries the goal the land picked. A linear conflict
/// rebases from the reviewed SHA and force-with-lease pushes the owner branch; a merge-carrying
/// conflict merges the reviewed SHA from the target tip and pushes the target. The reply-path
/// merge-back child, with no land goal, stays Shared in the owner's checkout.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandConflictResolverSpawnTests
{
    /// <summary>The owner row's stored RunnerId string. It is not a registered runner.</summary>
    private const string FixtureRunner = "fixture-runner";

    private const string OwnersWorktreeSentence = "You are in the owner's worktree";

    [Before(Class)]
    public static Task WarmSharedStoreAsync() => TestDbFixture.Lifecycle.EnsureReadyAsync();

    [Test]
    [Timeout(30_000)]
    public async Task C2448_merge_child_copies_the_owner_runner_and_is_a_worktree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var owned = Directory.CreateTempSubdirectory("c2448-owned").FullName;
        var repository = Directory.CreateTempSubdirectory("c2448-repo").FullName;
        try
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var parent = await SeedOwnerAsync(db, owned, repository);
            var startSha = new string('c', 40);

            var child = await CreateTaskService(db).CreateMergeTaskAsync(parent, ["conflicted.cs"], CancellationToken.None,
                "master", new string('d', 40), LandResolverGoal.RebaseOntoTarget, startSha);
            child.ShouldNotBeNull();
            await db.SaveChangesAsync();

            var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child!.Id);
            stored.Role.ShouldBe(AgentTaskRole.Merge);
            stored.RunnerId.ShouldBe(FixtureRunner, "the land child copies the owner's stored RunnerId");
            stored.Workspace.ShouldBe(WorkspaceMode.Worktree);
            // AgentTasks.WorkingDirectory is NOT NULL: a Worktree child names the repository it is cut from.
            stored.WorkingDirectory.ShouldBe(repository, "the child gets its own worktree, never the owner checkout");
            stored.RequestedWorktreeBaseMode.ShouldBe(RequestedWorktreeBaseMode.Target);
            stored.WorktreeBaseRequestedRef.ShouldBe(startSha);
            stored.WorktreeBasePreviewJson.ShouldBeNull();
            stored.MergeTargetRef.ShouldBe("master");
            stored.RepoPath.ShouldBe(repository);
            AgentTaskService.IsLandResolverChild(stored).ShouldBeTrue("settlement keeps merge-back away from this row");
        }
        finally
        {
            TryDelete(owned);
            TryDelete(repository);
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task C2448_linear_land_child_rebases_from_the_reviewed_sha()
    {
        using var repo = new ScratchGitRepo("antiphon-c2448-linear");
        using var remote = new TemporaryDirectory("antiphon-c2448-linear-remote");
        await ScratchGitRepo.GitInAsync(remote.Path, "init", "--bare");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.GitAsync("remote", "add", "origin", remote.Path);
        await repo.GitAsync("push", "-u", "origin", "master");

        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (land, service) = CreateLand(db, repo);
        var task = NewTask(repo.Path, mergeTarget: null);
        task.RunnerId = FixtureRunner;
        await service.CreateForTaskAsync(task, CancellationToken.None);
        task.Status = AgentTaskStatus.Succeeded;
        task.CompletedAt = DateTime.UtcNow;
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        await File.WriteAllTextAsync(Path.Combine(task.WorktreePath!, "shared.md"), "task version\n");
        await RequiredGitAsync(task.WorktreePath!, "add", "shared.md");
        await RequiredGitAsync(task.WorktreePath!, "commit", "-m", "task edit");
        await repo.CommitFileAsync("shared.md", "target version\n");
        await repo.GitAsync("push", "origin", "master");
        var targetSha = (await RequiredGitAsync(remote.Path, "rev-parse", "master")).Trim();
        var (request, sourceSha, _, sourceBranch, sourceFullRef) = await PublishAndRequestAsync(land, task);

        (await land.RunAsync(task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);

        var operation = await AssertBoundOperationAsync(db, task.Id, request.RequestId, sourceSha, sourceFullRef);
        operation.LastReason.ShouldBe("rebase_conflict");
        await AssertNeedsResolutionAsync(db, task.Id, request.RequestId, sourceSha, sourceFullRef, "shared.md");
        var child = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.ParentTaskId == task.Id);
        child.Role.ShouldBe(AgentTaskRole.Merge);
        child.RunnerId.ShouldBe(FixtureRunner);
        child.Workspace.ShouldBe(WorkspaceMode.Worktree);
        child.WorkingDirectory.ShouldBe(repo.Path);
        child.WorkingDirectory.ShouldNotBe(task.WorktreePath);
        child.Goal.ShouldNotContain(OwnersWorktreeSentence);
        child.WorktreeBaseRequestedRef.ShouldBe(operation.ReviewedSourceSha,
            "a linear resolver starts at the reviewed SHA, not at the target");
        child.WorktreeBaseRequestedRef.ShouldNotBe(targetSha);
        child.Goal.ShouldContain("--force-with-lease");
        child.Goal.ShouldContain($"HEAD:refs/heads/{sourceBranch}");
        child.Goal.ShouldContain("rebase");
        (await RequiredGitAsync(remote.Path, "rev-parse", "master")).Trim().ShouldBe(targetSha);
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2448_merge_carrying_land_child_merges_from_the_target_tip()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

        // Spawn arrangement: one Merge child with the release-gates goal.
        using (var repo = new ScratchGitRepo("antiphon-c2448-merge"))
        using (var remote = new TemporaryDirectory("antiphon-c2448-merge-remote"))
        {
            var arranged = await ArrangeMergeCarryingLandAsync(db, repo, remote, siblingsAtCap: false);
            var operation = await AssertBoundOperationAsync(db, arranged.Task.Id, arranged.RequestId,
                arranged.SourceSha, arranged.SourceFullRef);
            operation.LastReason.ShouldBe("merge_branch_needs_merge_role");
            operation.TargetBeforeSha.ShouldBe(arranged.TargetSha);
            await AssertNeedsResolutionAsync(db, arranged.Task.Id, arranged.RequestId, arranged.SourceSha,
                arranged.SourceFullRef, "shared.md");
            var child = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.ParentTaskId == arranged.Task.Id);
            child.Goal.ShouldNotContain("--force-with-lease", customMessage: "the merge goal never rewrites a branch");
            child.WorktreeBaseRequestedRef.ShouldBe(operation.TargetBeforeSha,
                "a merge resolver starts at the target tip, so its push fast-forwards the target");
            child.Goal.ShouldContain("git merge");
            child.Goal.ShouldContain(arranged.SourceSha);
            child.Goal.ShouldContain("git push origin HEAD:refs/heads/master");
            child.RunnerId.ShouldBe(FixtureRunner);
            child.Workspace.ShouldBe(WorkspaceMode.Worktree);
            child.WorkingDirectory.ShouldBe(repo.Path);
            (await RequiredGitAsync(remote.Path, "rev-parse", "master")).Trim().ShouldBe(arranged.TargetSha);
        }

        // Cap arrangement: the run is at its task cap, so there is no child and the request stays open.
        using (var repo = new ScratchGitRepo("antiphon-c2448-merge-cap"))
        using (var remote = new TemporaryDirectory("antiphon-c2448-merge-cap-remote"))
        {
            var arranged = await ArrangeMergeCarryingLandAsync(db, repo, remote, siblingsAtCap: true);
            (await db.AgentTasks.AsNoTracking().CountAsync(t => t.ParentTaskId == arranged.Task.Id)).ShouldBe(0);
            var rebase = await db.StageOutcomes.AsNoTracking()
                .SingleAsync(o => o.SubjectTaskId == arranged.Task.Id && o.Stage == OrchestrationStage.Rebase);
            rebase.Ref.ShouldBe("merge task cap reached");
            await AssertNeedsResolutionAsync(db, arranged.Task.Id, arranged.RequestId, arranged.SourceSha,
                arranged.SourceFullRef, "shared.md");
            (await RequiredGitAsync(remote.Path, "rev-parse", "master")).Trim().ShouldBe(arranged.TargetSha);
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task C2448_merge_back_child_stays_shared()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var owned = Directory.CreateTempSubdirectory("c2448-owned").FullName;
        var repository = Directory.CreateTempSubdirectory("c2448-repo").FullName;
        try
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var parent = await SeedOwnerAsync(db, owned, repository);

            var child = await CreateTaskService(db).CreateMergeTaskAsync(parent, ["conflicted.cs"], CancellationToken.None);
            child.ShouldNotBeNull();
            await db.SaveChangesAsync();

            var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child!.Id);
            stored.Workspace.ShouldBe(WorkspaceMode.Shared, "the merge-back helper edits the checkout that holds the conflict");
            stored.RunnerId.ShouldBeNull();
            Path.GetFullPath(stored.WorkingDirectory!).ShouldBe(Path.GetFullPath(owned));
            stored.WorktreeBaseRequestedRef.ShouldBeNull();
            stored.RequestedWorktreeBaseMode.ShouldBe(RequestedWorktreeBaseMode.Auto);
            AgentTaskService.IsLandResolverChild(stored).ShouldBeFalse("the reply-path child keeps today's settlement");
        }
        finally
        {
            TryDelete(owned);
            TryDelete(repository);
        }
    }

    private sealed record MergeCarryingLand(
        AgentTask Task, Guid RequestId, string SourceSha, string SourceFullRef, string TargetSha);

    /// <summary>
    /// The CARD-1637 containing-target shape: the branch merges the target once and resolves the conflict in
    /// its merge commit, so the flattening rebase conflicts. The land is run once.
    /// </summary>
    private static async Task<MergeCarryingLand> ArrangeMergeCarryingLandAsync(
        AppDbContext db, ScratchGitRepo repo, TemporaryDirectory remote, bool siblingsAtCap)
    {
        await ScratchGitRepo.GitInAsync(remote.Path, "init", "--bare");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.GitAsync("remote", "add", "origin", remote.Path);
        await repo.GitAsync("push", "-u", "origin", "master");

        var (land, service) = CreateLand(db, repo);
        var task = NewTask(repo.Path, mergeTarget: null);
        task.RunnerId = FixtureRunner;
        await service.CreateForTaskAsync(task, CancellationToken.None);
        task.Status = AgentTaskStatus.Succeeded;
        task.CompletedAt = DateTime.UtcNow;
        db.AgentTasks.Add(task);
        if (siblingsAtCap)
        {
            // CreateLand's task service caps a run at 40 tasks; the owner plus these is over it.
            for (var i = 0; i < 40; i++)
            {
                var sibling = NewTask(repo.Path, mergeTarget: null);
                sibling.RootTaskId = task.RootTaskId;
                sibling.Status = AgentTaskStatus.Succeeded;
                db.AgentTasks.Add(sibling);
            }
        }
        await db.SaveChangesAsync();
        await File.WriteAllTextAsync(Path.Combine(task.WorktreePath!, "shared.md"), "task version\n");
        await RequiredGitAsync(task.WorktreePath!, "add", "shared.md");
        await RequiredGitAsync(task.WorktreePath!, "commit", "-m", "task edit");
        await repo.CommitFileAsync("shared.md", "target version\n");
        await repo.GitAsync("push", "origin", "master");
        var targetSha = (await RequiredGitAsync(remote.Path, "rev-parse", "master")).Trim();
        (await ScratchGitRepo.GitInAsync(task.WorktreePath!, "merge", "--no-edit", "master")).Ok.ShouldBeFalse();
        await File.WriteAllTextAsync(Path.Combine(task.WorktreePath!, "shared.md"), "merged version\n");
        await RequiredGitAsync(task.WorktreePath!, "add", "shared.md");
        await RequiredGitAsync(task.WorktreePath!, "commit", "--no-edit");
        var (request, sourceSha, _, _, sourceFullRef) = await PublishAndRequestAsync(land, task);

        (await land.RunAsync(task.Id, null, CancellationToken.None)).ShouldBe(LandRunResult.Complete);
        return new MergeCarryingLand(task, request.RequestId, sourceSha, sourceFullRef, targetSha);
    }

    private static async Task<AgentTask> SeedOwnerAsync(AppDbContext db, string owned, string repository)
    {
        var id = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "conflicted owner",
            Goal = "finish the slice",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code,
            ModelLevel = AgentModelLevel.High,
            Workspace = WorkspaceMode.Worktree,
            RunnerId = FixtureRunner,
            WorkingDirectory = repository,
            WorktreePath = owned,
            WorktreeBranch = "feat/card-task-owned",
            MergeTargetRef = "master",
            RepoPath = repository,
            Status = AgentTaskStatus.Blocked,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return await db.AgentTasks.SingleAsync(t => t.Id == id);
    }

    private static AgentTaskService CreateTaskService(AppDbContext db) => new(
        new AgentTaskStore(db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
        Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }),
        new MockEventBus(),
        new RecordingSessionStopper(),
        TimeProvider.System,
        NullLogger<AgentTaskService>.Instance);

    private static void TryDelete(string path)
    {
        try { ReadOnlyDirectory.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
