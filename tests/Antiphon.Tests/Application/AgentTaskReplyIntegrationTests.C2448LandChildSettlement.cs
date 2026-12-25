using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2448 Review r1 D-1: a land-spawned Merge child is a Worktree task whose MergeTargetRef is the land target.
/// Settling it Succeeded through <see cref="AgentTaskReplyService.OnTurnEndAsync"/> must never take the ordinary
/// merge-back path: the local target ref and the target's checkout stay exactly where they were, and only the
/// containment gate decides the owner's NeedsResolution request. One test per land goal.
/// </summary>
public partial class AgentTaskReplyIntegrationTests
{
    private const string LandChildOwnerBranch = "feat/card-task-c2448-land";

    [Test]
    [Timeout(120_000)]
    public async Task C2448_rebase_land_child_settles_without_moving_the_local_target()
    {
        using var repo = new ScratchGitRepo("antiphon-c2448-rebase-child");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "work.md", "reviewed work\n");
        // The target moved after Review: the land's rebase is what stopped.
        await repo.CommitFileAsync("other.md", "target moved\n");
        await repo.GitAsync("push", "origin", "master");
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "rebase");
        var child = await SeedLandChildAsync(factory, repo, ownerId, reviewed);
        // The RebaseOntoTarget goal: start at R, rebase onto the target, force-with-lease push only the owner branch.
        var worktree = child.Task.WorktreePath!;
        (await ScratchGitRepo.GitInAsync(worktree, "reset", "--hard", reviewed)).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "rebase", "master")).Ok.ShouldBeTrue();
        var pushed = (await ScratchGitRepo.GitInAsync(worktree, "rev-parse", "HEAD")).StdOut.Trim();
        (await ScratchGitRepo.GitInAsync(worktree, "push", $"--force-with-lease=refs/heads/{LandChildOwnerBranch}:{reviewed}",
            "origin", $"HEAD:refs/heads/{LandChildOwnerBranch}")).Ok.ShouldBeTrue();
        var target = await ReadTargetAsync(repo);

        await SettleLandChildAsync(factory, child, "Rebased and pushed the owner branch.");

        await AssertLandChildLeftTargetAloneAsync(repo, child.Task, target, "rebase");
        var arranged = new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed);
        await AssertStillOpenAsync(arranged, "rebase");
        var conflicted = await ConflictedAsync(arranged);
        conflicted.ShouldContain(pushed, customMessage: "the gate names the rebased successor");
        conflicted.ShouldContain($"--expected-source-sha {pushed} fails with land_request_identity_conflict",
            customMessage: "a plain land of the successor is refused while the request expects R");
        conflicted.ShouldContain("--from-task", customMessage: "only a recovery land gets through");
    }

    [Test]
    [Timeout(120_000)]
    public async Task C2448_merge_land_child_settles_without_moving_the_local_target()
    {
        using var repo = new ScratchGitRepo("antiphon-c2448-merge-child");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "shared.md", "owner version\n");
        // The target changed the same lines, so replaying R onto the target conflicts.
        await repo.CommitFileAsync("shared.md", "target version\n");
        await repo.GitAsync("push", "origin", "master");
        var targetTip = (await repo.GitReadAsync("rev-parse", "master")).Trim();
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "merge");
        var child = await SeedLandChildAsync(factory, repo, ownerId, targetTip);
        // The MergeReviewedTip goal: start at the target tip, merge R keeping it a parent, fast-forward push the target.
        var worktree = child.Task.WorktreePath!;
        (await ScratchGitRepo.GitInAsync(worktree, "reset", "--hard", targetTip)).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "merge", "--no-ff", "--no-edit", reviewed)).Ok
            .ShouldBeFalse("the arrangement needs a real merge conflict");
        await File.WriteAllTextAsync(Path.Combine(worktree, "shared.md"), "resolved version\n");
        (await ScratchGitRepo.GitInAsync(worktree, "add", "shared.md")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "commit", "--no-edit")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "rev-parse", "HEAD^2")).StdOut.Trim().ShouldBe(reviewed);
        (await ScratchGitRepo.GitInAsync(worktree, "push", "origin", "HEAD:refs/heads/master")).Ok.ShouldBeTrue();
        var target = await ReadTargetAsync(repo);

        await SettleLandChildAsync(factory, child, "Merged the reviewed tip and pushed master.");

        await AssertLandChildLeftTargetAloneAsync(repo, child.Task, target, "merge");
        await using (var db = CreateContext())
            (await db.AgentTasks.CountAsync(t => t.ParentTaskId == child.Task.Id))
                .ShouldBe(0, "no legacy merge-back grandchild flattens the merge");
        await AssertSupersededAsync(new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed), "merge");
    }

    private sealed record LandChild(AgentTask Task, Guid SessionId);

    private sealed record LocalTarget(string Ref, string CheckoutHead, string CheckoutStatus, string Listing);

    /// <summary>R on the owner branch, pushed; the main checkout is back on master afterwards. Returns R.</summary>
    private static async Task<string> CommitReviewedOwnerBranchAsync(ScratchGitRepo repo, string path, string content)
    {
        // The repository ignores the runtime report store (.gitignore), so settlement reports keep the checkout clean.
        Directory.CreateDirectory(Path.Combine(repo.Path, ".git", "info"));
        await File.AppendAllTextAsync(Path.Combine(repo.Path, ".git", "info", "exclude"), "\n.antiphon/\n");
        await repo.GitAsync("checkout", "-b", LandChildOwnerBranch);
        await repo.CommitFileAsync(path, content);
        var reviewed = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        await repo.GitAsync("push", "origin", $"HEAD:refs/heads/{LandChildOwnerBranch}");
        await repo.GitAsync("checkout", "master");
        return reviewed;
    }

    private static async Task<(Guid OwnerId, Guid RequestId)> SeedLandChildOwnerAsync(ScratchGitRepo repo, string reviewed,
        string name)
    {
        var ownerId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        // The owner's own checkout is a separate directory; the main checkout holds master, the land target.
        var ownerCheckout = Path.Combine(repo.WorktreeRoot, "owner-" + name);
        await using var db = CreateContext();
        db.AgentTasks.Add(new AgentTask
        {
            Id = ownerId, RootTaskId = ownerId, Title = "C2448 land child owner " + name, Goal = "land the reviewed work",
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repo.Path, WorktreePath = ownerCheckout, RepoPath = repo.Path,
            WorktreeBranch = LandChildOwnerBranch, MergeTargetRef = "master",
            Status = AgentTaskStatus.Blocked, FailureReason = "Landing rebase conflicted.",
            CurrentLandRequestId = requestId, LandRequestedAt = DateTime.UtcNow.AddMinutes(-5),
            LandStartedAt = DateTime.UtcNow.AddMinutes(-4), LandAttempt = 1, CreatedAt = DateTime.UtcNow,
        });
        db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
        {
            Id = requestId, TaskId = ownerId, RequestedAt = DateTime.UtcNow.AddMinutes(-5),
            LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
            State = LandRequestState.NeedsResolution, IsPending = true, RecoveryMode = LandRecoveryMode.None,
            ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = null, ExpectedSourceSha = reviewed,
        });
        await db.SaveChangesAsync();
        return (ownerId, requestId);
    }

    /// <summary>
    /// The row <see cref="AgentTaskService.CreateMergeTaskAsync"/> writes for a land child (CP-1 pins the same
    /// shape on the real spawner), dispatched into its own worktree the way the dispatcher provisions one.
    /// </summary>
    private static async Task<LandChild> SeedLandChildAsync(TestScopeFactory factory, ScratchGitRepo repo, Guid ownerId,
        string startRef, Guid? parentSessionId = null)
    {
        var (task, sessionId) = await SeedDispatchedTaskAsync(repo.Path, parentSessionId, configure: t =>
        {
            t.RootTaskId = ownerId;
            t.ParentTaskId = ownerId;
            t.Role = AgentTaskRole.Merge;
            t.ModelLevel = AgentModelLevel.High;
            t.Workspace = WorkspaceMode.Worktree;
            t.RepoPath = repo.Path;
            t.MergeTargetRef = "master";
            t.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target;
            t.WorktreeBaseRequestedRef = startRef;
            t.Ephemeral = true;
            t.MaxAttempts = 2;
            t.CommitOnSettle = CommitOnSettlePolicy.Never;
            // Git commit times have whole-second precision: dispatch strictly before the resolver commits.
            t.DispatchedAt = DateTime.UtcNow.AddMinutes(-1);
        });
        await CreateWorktreeForAsync(factory, task);
        task.WorktreePath.ShouldNotBeNull();
        return new LandChild(task, sessionId);
    }

    private static async Task SettleLandChildAsync(TestScopeFactory factory, LandChild child, string report)
    {
        await SeedTurnAsync(child.SessionId, DelegationReportFormatter.TaskMarker(child.Task.Id), report);
        await CreateService(factory).OnTurnEndAsync(child.SessionId, CancellationToken.None);
    }

    private static async Task<LocalTarget> ReadTargetAsync(ScratchGitRepo repo) => new(
        (await repo.GitReadAsync("rev-parse", "refs/heads/master")).Trim(),
        (await repo.GitReadAsync("rev-parse", "HEAD")).Trim(),
        (await repo.GitReadAsync("status", "--porcelain")).Trim(),
        string.Join("\n", Directory.EnumerateFiles(repo.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal)));

    private static async Task AssertLandChildLeftTargetAloneAsync(ScratchGitRepo repo, AgentTask child, LocalTarget before,
        string name)
    {
        await using (var db = CreateContext())
        {
            var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded, name + ": " + settled.FailureReason);
            AgentTaskService.IsLandResolverChild(settled).ShouldBeTrue(name + ": the fixture row has the land child shape");
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == child.Id && e.Type == AgentTaskEventType.Completed
                && e.Detail.Contains("a land resolver child never merges back"))).ShouldBe(1, name + ": the branch is kept");
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == child.Id && e.Type == AgentTaskEventType.Conflicted))
                .ShouldBe(0, name + ": the land child never rebases onto the local target");
        }
        var after = await ReadTargetAsync(repo);
        after.Ref.ShouldBe(before.Ref, name + ": the local target ref must not move to the resolver's unreviewed branch");
        after.CheckoutHead.ShouldBe(before.CheckoutHead, name + ": the target's checkout HEAD must not move");
        after.CheckoutStatus.ShouldBe(before.CheckoutStatus, name + ": the target's checkout must stay clean");
        after.Listing.ShouldBe(before.Listing, name + ": the target's checkout files must not change");
    }
}
