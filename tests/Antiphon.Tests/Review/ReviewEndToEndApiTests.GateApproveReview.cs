using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #343: with <c>GateApprovePostsReview</c> <c>review</c>, a person's Approve at the approval gate posts one approving review by
    /// the bot at the reviewed head that names the person, the gate and why it asked; so on a branch that requires one approving review
    /// the merge gate shows nothing missing and its Merge succeeds.
    /// </summary>
    [Test]
    public async Task C343_a_gate_approve_posts_one_approving_review_naming_the_person_so_a_protected_branch_merges()
    {
        const int number = 3430;
        var pr = factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        pr.RequiredApprovals = 1;
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var configured = policy.GateApprovePostsReview;
        using var client = factory.CreateClient();
        try
        {
            policy.GateApprovePostsReview = ReviewGateApprovalReview.Review;
            var id = await StartRunAsync(client, number);
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");

            run = await WaitForGateAsync(client, id, "MergeGate");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "one approving review, at the reviewed head");
            var body = pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
            body.ShouldStartWith($"Approved in Antiphon by lee at the approval gate ([view the review in Antiphon](<https://antiphon.test/reviews/{id}>)).");
            body.ShouldContain($"The gate asked a person because:\n- {ReviewSummaryRenderer.Literal(ExternalContractReason)}");
            OpenGate(run, "MergeGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!)
                .ShouldNotContain(r => r.Contains("still needs", StringComparison.Ordinal), "the bot's review satisfies the branch");
            (await ApprovalRecordAsync(Guid.Parse(id))).GateReview.ShouldBe("posted");

            await DecideAsync(client, OpenGate(run, "MergeGate"), "lee");
            await WaitForAsync(client, id, "AwaitingMerge");
            pr.Read(p => p.Merges.ToList()).ShouldBe([(HeadSha, "rebase")]);
        }
        finally
        {
            policy.GateApprovePostsReview = configured;
        }
    }

    /// <summary>
    /// GitHub #343: with <c>none</c> (the default) the gate approval posts no review, so on a branch that requires one the merge gate says
    /// GitHub still needs an approving review before anyone presses Merge (a reason on the gate and a run warning); a Merge pressed anyway is
    /// refused with GitHub's 405, and the run and the PR say why instead of parking silently.
    /// </summary>
    [Test]
    public async Task C343_without_a_gate_review_the_merge_gate_says_github_needs_one_and_a_refused_merge_is_explained()
    {
        const int number = 3431;
        var pr = factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        pr.RequiredApprovals = 1;
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var id = await StartRunAsync(client, number);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");
        run = await WaitForGateAsync(client, id, "MergeGate");
        pr.Read(p => p.Approvals.Count).ShouldBe(0, "none posts no review");
        (await ApprovalRecordAsync(Guid.Parse(id))).GateReview.ShouldBeNull();
        var needs = $"GitHub still needs 1 approving review from someone with write access before it will merge (https://github.test/acme/widgets/pull/{number})";
        OpenGate(run, "MergeGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()!).ShouldContain(r => r.StartsWith(needs, StringComparison.Ordinal));
        (await NodeAsync(Guid.Parse(id), "merge-gate")).Warnings.ShouldNotBeNull().ShouldContain(w => w.StartsWith(needs, StringComparison.Ordinal));

        await DecideAsync(client, OpenGate(run, "MergeGate"), "lee");
        await WaitForAsync(client, id, "AwaitingMerge");
        pr.Read(p => p.Merges.Count).ShouldBe(0);
        var merge = await NodeAsync(Guid.Parse(id), "merge");
        merge.Summary.ShouldNotBeNull().ShouldContain("GitHub needs an approving review before it merges (GitHub PUT repos/acme/widgets/pulls/3431/merge: "
            + "HTTP 405: At least 1 approving review is required by reviewers with write access)");
        merge.Warnings.ShouldNotBeNull().ShouldContain(w => w.Contains("Review:Policy:GateApprovePostsReview to review", StringComparison.Ordinal));
        pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith("**Antiphon review** · merge: GitHub needs an approving review before it merges");
    }

    private static async Task DecideAsync(HttpClient client, JsonElement gate, string by)
    {
        using var request = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/decision", by, new { decision = "Approve" });
        using var decided = await client.SendAsync(request);
        decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
    }

    private async Task<Antiphon.Server.Domain.Entities.ReviewNodeExecution> NodeAsync(Guid runId, string nodeId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.RunId == runId && n.NodeId == nodeId && n.ItemKey == null).OrderByDescending(n => n.Sequence).FirstAsync();
    }

    private async Task<ApprovalRecord> ApprovalRecordAsync(Guid runId) =>
        ReviewWalk.Output<ApprovalRecord>(await NodeAsync(runId, "human-approve")).ShouldNotBeNull();
}
