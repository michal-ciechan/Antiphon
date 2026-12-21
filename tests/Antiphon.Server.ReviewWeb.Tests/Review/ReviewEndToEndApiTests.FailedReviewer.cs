using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string FailedGroupError = "Reviewer seed-0004 (Claude Code opus) failed: claude -p reported an error (exit 1): overloaded";

    /// <summary>
    /// GitHub #367: one reviewer group that fails does not throw away the others. <c>retried</c>: the group's call fails once and is
    /// started again, alone, so the run is reviewed in full and the bot approves. <c>failed</c>: it fails again, so the review goes on
    /// with the group that answered (its finding is kept), the failed group's check is unverified with the reason, the run warns, and
    /// a person decides at the approval gate.
    /// </summary>
    [Test]
    [Arguments(3671, "retried")]
    [Arguments(3672, "failed")]
    public async Task GH367_a_failed_reviewer_group_is_started_again_once_and_then_leaves_its_checks_to_a_person(int number, string variant)
    {
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.9, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "minor", 0.9, "src/Lease.cs", "_released = true;", AdviceTitle, "Set it before the release."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var ownChecks = policy.OwnGroupChecks;
        var calls = 0;
        factory.Reviewer.Respond = request => request.PrNumber == number && request.GroupKey == "seed-0004"
            && (Interlocked.Increment(ref calls) == 1 || variant == "failed")
            ? throw new ReviewAgentRunnerException(FailedGroupError)
            : (ReviewAgentResult?)null;
        using var client = factory.CreateClient();
        try
        {
            policy.OwnGroupChecks = ["SEED-0004"];
            // The minor finding is advice, so only a failed reviewer sends the run to a person.
            var id = await StartWithPolicyAsync(client, number, new { approval = new { blockAtLeast = "major" } });
            var run = await WaitForGateAsync(client, id, variant == "retried" ? "MergeGate" : "ApprovalGate");

            Reviewers(run, 1).ShouldBe(["correctness", "seed-0004"]);
            factory.Reviewer.Requests.Count(r => r.PrNumber == number && r.GroupKey == "correctness")
                .ShouldBe(1, "the group that answered is not paid for again");
            factory.Reviewer.Requests.Count(r => r.PrNumber == number && r.GroupKey == "seed-0004").ShouldBe(2, "one failed call, started again once");
            (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem().GetProperty("title").GetString().ShouldBe(AdviceTitle);

            await using var reader = factory.Services.CreateAsyncScope();
            var nodes = await reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                .Where(n => n.RunId == Guid.Parse(id) && n.Iteration == 1).ToListAsync();
            var child = nodes.Single(n => n.NodeId == "reviewer" && n.ItemKey == "seed-0004");
            var review = nodes.Single(n => n.NodeId == "review" && n.ItemKey == null);
            var collate = nodes.Single(n => n.NodeId == "collate" && n.ItemKey == null);
            var collated = ReviewWalk.Output<CollateOutput>(collate).ShouldNotBeNull();
            var approval = Node(run, 1, "needs-human-approval");
            review.Status.ShouldBe(ReviewNodeStatus.Succeeded);
            if (variant == "retried")
            {
                child.Status.ShouldBe(ReviewNodeStatus.Succeeded);
                child.Summary.ShouldNotBeNull().ShouldContain($"started again once after it failed: {FailedGroupError}");
                ReviewWalk.Output<ReviewerOutput>(child).ShouldNotBeNull().FailureRetry.ShouldBe(FailedGroupError);
                collated.FailedReviewers.ShouldBeNull();
                collated.UnverifiedChecks.ShouldNotContain("SEED-0004");
                approval.GetProperty("outcome").GetString().ShouldBe("no");
                return;
            }

            child.Status.ShouldBe(ReviewNodeStatus.Failed);
            child.Summary.ShouldBe(FailedGroupError);
            review.Summary.ShouldNotBeNull().ShouldStartWith("1 reviewers done: correctness 1\n1 failed (checks unverified): seed-0004: ");
            review.Warnings.ShouldNotBeNull().ShouldContain(
                $"Reviewer seed-0004 failed, so its checks (SEED-0004) were not run and a person decides: {FailedGroupError}");
            var failed = collated.FailedReviewers.ShouldNotBeNull().ShouldHaveSingleItem();
            (failed.Group, failed.Reason).ShouldBe(("seed-0004", FailedGroupError));
            failed.Checks.ShouldBe(["SEED-0004"]);
            collated.UnverifiedChecks.ShouldContain("SEED-0004");
            collate.Summary.ShouldNotBeNull().ShouldContain($"Reviewer seed-0004 failed, so its checks are unverified (SEED-0004): {FailedGroupError}");
            approval.GetProperty("outcome").GetString().ShouldBe("yes");
            approval.GetProperty("summary").GetString()!
                .ShouldContain($"reviewer seed-0004 failed, so its checks (SEED-0004) were not run: {FailedGroupError}");
            run.GetProperty("status").GetString().ShouldBe("AtGate");
        }
        finally
        {
            factory.Reviewer.Respond = null;
            policy.OwnGroupChecks = ownChecks;
        }
    }
}
