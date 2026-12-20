using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2583 D-3..D-7: a land resolver child that reports done while the target lacks the reviewed SHA R and the owner
/// branch never moved published nothing, so it settles Failed with <c>merge_helper_unpublished</c>, its caller reads
/// the reason, and the staged resolution stays in its worktree. A child whose push made the target contain R stays
/// Succeeded (R-4).
/// </summary>
public partial class AgentTaskReplyIntegrationTests
{
    private const string UnpublishedCode = "merge_helper_unpublished";

    [Test]
    [Timeout(35_000)]
    public async Task C2583_rebase_land_child_with_a_staged_resolution_settles_failed()
    {
        using var repo = new ScratchGitRepo("antiphon-c2583-rebase-staged");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "shared.md", "owner version\n");
        await repo.CommitFileAsync("shared.md", "target version\n");
        await repo.GitAsync("push", "origin", "master");
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "rebase-staged");
        var parentSession = await SeedSessionAsync(repo.Path);
        var child = await SeedLandChildAsync(factory, repo, ownerId, reviewed, parentSession);
        // The rebase goal stops on a real conflict; the child resolves and stages it, then neither continues nor pushes.
        var worktree = child.Task.WorktreePath!;
        (await ScratchGitRepo.GitInAsync(worktree, "reset", "--hard", reviewed)).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "rebase", "master")).Ok
            .ShouldBeFalse("the arrangement needs a real rebase conflict");
        await File.WriteAllTextAsync(Path.Combine(worktree, "shared.md"), "resolved version\n");
        (await ScratchGitRepo.GitInAsync(worktree, "add", "shared.md")).Ok.ShouldBeTrue();
        var target = await ReadTargetAsync(repo);

        await SettleLandChildAsync(factory, child, "Resolved the rebase conflict.");

        var arranged = new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed);
        await AssertUnpublishedFailedAsync(repo, worktree, arranged, target, "rebase");
        await using var db = CreateContext();
        var note = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == parentSession);
        note.Body.ShouldContain(UnpublishedCode, customMessage: "the caller must read why done became Failed");
    }

    [Test]
    [Timeout(35_000)]
    public async Task C2583_merge_land_child_with_a_staged_merge_settles_failed()
    {
        using var repo = new ScratchGitRepo("antiphon-c2583-merge-staged");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "shared.md", "owner version\n");
        await repo.CommitFileAsync("shared.md", "target version\n");
        await repo.GitAsync("push", "origin", "master");
        var targetTip = (await repo.GitReadAsync("rev-parse", "master")).Trim();
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "merge-staged");
        var child = await SeedLandChildAsync(factory, repo, ownerId, targetTip);
        // The merge goal: merge R from the target tip, resolve and stage, leave MERGE_HEAD; no commit, no push.
        var worktree = child.Task.WorktreePath!;
        (await ScratchGitRepo.GitInAsync(worktree, "reset", "--hard", targetTip)).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "merge", "--no-ff", "--no-edit", reviewed)).Ok
            .ShouldBeFalse("the arrangement needs a real merge conflict");
        await File.WriteAllTextAsync(Path.Combine(worktree, "shared.md"), "resolved version\n");
        (await ScratchGitRepo.GitInAsync(worktree, "add", "shared.md")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(worktree, "rev-parse", "-q", "--verify", "MERGE_HEAD")).StdOut.Trim()
            .ShouldBe(reviewed, "the merge is staged, not committed");
        var target = await ReadTargetAsync(repo);

        await SettleLandChildAsync(factory, child, "Merged the reviewed tip.");

        await AssertUnpublishedFailedAsync(repo, worktree,
            new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed), target, "merge");
    }

    [Test]
    [Timeout(35_000)]
    public async Task C2583_land_child_that_fast_forwards_the_target_to_r_stays_succeeded()
    {
        using var repo = new ScratchGitRepo("antiphon-c2583-ff-target");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "work.md", "reviewed work\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var (ownerId, requestId) = await SeedLandChildOwnerAsync(repo, reviewed, "ff-target");
        var child = await SeedLandChildAsync(factory, repo, ownerId, reviewed);
        // The owner branch never moves, but the target now publishes R itself: Supersede with Pushed == R.
        (await ScratchGitRepo.GitInAsync(child.Task.WorktreePath!, "push", "origin", $"{reviewed}:refs/heads/master")).Ok
            .ShouldBeTrue();

        await SettleLandChildAsync(factory, child, "Fast-forwarded master to the reviewed tip.");

        await using (var db = CreateContext())
        {
            var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child.Task.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded, settled.FailureReason);
        }
        await AssertSupersededAsync(new ContainmentArrangement(ownerId, requestId, child.Task.Id, reviewed), "ff-target");
    }

    /// <summary>
    /// CARD-2619 D-4: only the server's own unpublished verdict gets the reason-as-detail treatment. A land child's own
    /// failed report whose first line merely starts with the code keeps the ordinary reported detail.
    /// </summary>
    [Test]
    [Timeout(35_000)]
    public async Task C2619_land_child_failed_report_starting_with_the_unpublished_code_keeps_its_own_detail()
    {
        using var repo = new ScratchGitRepo("antiphon-c2619-own-failed");
        await repo.CommitFileAsync("shared.md", "base\n");
        await repo.AddBareOriginAsync();
        var reviewed = await CommitReviewedOwnerBranchAsync(repo, "work.md", "reviewed work\n");
        var factory = new TestScopeFactory(repo.WorktreeRoot);

        var (ownerId, _) = await SeedLandChildOwnerAsync(repo, reviewed, "own-failed");
        var child = await SeedLandChildAsync(factory, repo, ownerId, reviewed);
        const string firstLine = UnpublishedCode + ": copied prefix";
        var report = $"{firstLine}\n\nreal failure text\n\n[antiphon-report:{DelegationReportFormatter.Short(child.Task.Id)} failed]";

        await SettleLandChildAsync(factory, child, report);

        await using var db = CreateContext();
        var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == child.Task.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Failed, settled.FailureReason);
        AgentTaskService.IsLandResolverChild(settled).ShouldBeTrue("the fixture row has the land child shape");
        settled.FailureReason.ShouldBe(firstLine, "the delegate's own failed verdict keeps its first line as the reason");
        var failed = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == child.Task.Id && e.Type == AgentTaskEventType.Failed);
        failed.Detail.ShouldNotBe(settled.FailureReason,
            "a copied code prefix is not the server's unpublished verdict, so the event keeps the reported detail");
        failed.Detail.ShouldStartWith("Delegate reported ");
    }

    /// <summary>The shared V-2/V-3 assertions.</summary>
    private static async Task AssertUnpublishedFailedAsync(ScratchGitRepo repo, string worktree,
        ContainmentArrangement arranged, LocalTarget before, string name)
    {
        string? reason;
        await using (var db = CreateContext())
        {
            var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == arranged.HelperId);
            settled.Status.ShouldBe(AgentTaskStatus.Failed, name + ": a staged-only resolution published nothing");
            AgentTaskService.IsLandResolverChild(settled).ShouldBeTrue(name + ": the fixture row has the land child shape");
            reason = settled.FailureReason;
            reason.ShouldNotBeNull(name);
            reason.ShouldStartWith(UnpublishedCode, customMessage: name);
            reason.ShouldContain(arranged.ReviewedSha, customMessage: name);
            reason.ShouldContain(LandChildOwnerBranch, customMessage: name);
            (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == arranged.HelperId
                && e.Type == AgentTaskEventType.Failed && e.Detail == reason))
                .ShouldBe(1, name + ": the Failed event carries the reason");
        }
        await AssertStillOpenAsync(arranged, name);
        (await ConflictedAsync(arranged)).ShouldContain("ended Failed", customMessage: name);
        var after = await ReadTargetAsync(repo);
        after.ShouldBe(before, name + ": the local target and its checkout stay untouched");
        (await ScratchGitRepo.GitInAsync(worktree, "diff", "--cached", "--name-only")).StdOut
            .ShouldContain("shared.md", customMessage: name + ": the staged resolution survives settlement");
    }
}
