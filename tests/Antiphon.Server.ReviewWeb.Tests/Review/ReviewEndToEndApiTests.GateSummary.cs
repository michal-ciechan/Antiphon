using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string ExternalContractReason = "blast radius: external contract 5 >= 4 (HumanRequiredExternalContractAtLeast)";

    /// <summary>
    /// GitHub #135 through the real steps: round 1 posts a major, the author fixes it, and round 2 is clean but the change now
    /// touches an external contract. The approval gate posts a round summary (the fix, the reason, the gate link) and sets
    /// <c>antiphon/approval</c> pending with the short reason. Another round with a steer is posted once (a repeated decision is
    /// refused and posts nothing), round 3's gate posts its own summary, and the approval is posted. The merge gate posts nothing,
    /// and no review or comment has an empty body.
    /// </summary>
    [Test]
    public async Task A_clean_round_that_needs_a_person_posts_its_round_summary_and_each_gate_decision_once()
    {
        const int number = 13501;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        pr.Read(p => p.ConversationReplies.Count).ShouldBe(0, "a round with findings waits for fixes, not for a person");

        // Round 2: the fix check closes F1, nothing new is found, but a person must approve.
        factory.Decisions.Categorise(externalContract: 0.9).Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        Node(run, 2, "route").GetProperty("outcome").GetString().ShouldBe("clean");
        Node(run, 2, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("yes");

        var link = $"https://antiphon.test/reviews/{id}";
        var summary = pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem());
        summary.ShouldStartWith("**Antiphon review**, round 2 (iteration 2): no open findings (F1 fixed");
        summary.ShouldContain("A human approval is still required because:\n");
        summary.ShouldContain($"- {ReviewSummaryRenderer.Literal(ExternalContractReason)}");
        summary.ShouldContain($"[Open the gate in Antiphon](<{link}>)");
        var approval = pr.Status("antiphon/approval", FixedHeadSha).ShouldNotBeNull();
        approval.State.ShouldBe(CodeHostStatusState.Pending);
        approval.Description.ShouldStartWith("Human approval: ");
        approval.Description.ShouldContain("external contract");
        approval.Description.Length.ShouldBeLessThanOrEqualTo(140);
        approval.TargetUrl.ShouldBe(link);

        // Another round with a steer is posted once; deciding the decided gate again is refused and posts nothing.
        var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString();
        var steer = new { decision = "AnotherRound", steerPrompt = "Check every caller of SaveAsync" };
        using (var byLee = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "lee", steer))
        using (var decided = await client.SendAsync(byLee))
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        using (var again = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "lee", steer))
        using (var refused = await client.SendAsync(again))
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        // Round 3 is clean too and the approval is sticky: its own gate posts its own summary, then lee approves. The decision is
        // posted before the executor is woken, so it comes before round 3's summary.
        run = await WaitForGateAsync(client, id, "ApprovalGate");
        var replies = pr.Read(p => p.ConversationReplies.ToList());
        replies.Count.ShouldBe(3, "one post for the decision, none for the refused repeat, then round 3's summary");
        replies[1].ShouldStartWith("**Antiphon review** · approval gate decided: lee asked for another round (round 3).\n\nSteer: ");
        replies[1].ShouldContain(ReviewSummaryRenderer.Literal(steer.steerPrompt));
        replies[2].ShouldStartWith("**Antiphon review**, round 3 (iteration 3): no open findings.");
        replies[2].ShouldContain(ReviewSummaryRenderer.Literal("an earlier round needed a human approval (sticky)"));
        pr.Status("antiphon/approval", FixedHeadSha)!.Description.ShouldStartWith("Human approval: earlier round; ");

        var secondGate = OpenGate(run, "ApprovalGate").GetProperty("id").GetString();
        secondGate.ShouldNotBe(gateId);
        using (var byLee = Request(HttpMethod.Post, $"/api/review-gates/{secondGate}/decision", "lee", new { decision = "Approve" }))
        using (var decided = await client.SendAsync(byLee))
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        await WaitForGateAsync(client, id, "MergeGate");
        replies = pr.Read(p => p.ConversationReplies.ToList());
        replies.Count.ShouldBe(4, "the merge gate posts no round summary");
        replies[3].ShouldBe($"**Antiphon review** · approval gate decided: approved by lee.\n\n[View this review in Antiphon](<{link}>)\n");
        pr.Status("antiphon/approval", FixedHeadSha)!.Description.ShouldBe("Approved by lee");

        replies.ShouldAllBe(r => !string.IsNullOrWhiteSpace(r));
        pr.Read(p => p.Reviews.ToList()).ShouldAllBe(r => !string.IsNullOrWhiteSpace(r.Body));
    }

    /// <summary>
    /// GitHub #135 on a dry run (GitHub #88, #105): a clean round that needs a person ends Closed at the approval gate. The pending
    /// status with its short reason and the round summary are recorded among the dry run's writes, and nothing reaches the PR.
    /// </summary>
    [Test]
    public async Task A_dry_run_at_an_approval_gate_records_the_round_summary_and_status_and_posts_nothing()
    {
        const int number = 13502;
        var pr = factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForAsync(client, id, "Closed");

        Node(run, 1, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("yes");
        Node(run, 1, "human-approve").GetProperty("outcome").GetString().ShouldBe("would-wait");
        pr.Read(p => (p.ConversationReplies.Count, p.Statuses.Count, p.Reviews.Count)).ShouldBe((0, 0, 0), "a dry run sends nothing");
        var writes = run.GetProperty("dryRunWrites").EnumerateArray().ToList();
        var comment = writes.Single(w => w.GetProperty("kind").GetString() == "comment").GetProperty("body").GetString()!;
        comment.ShouldStartWith("**Antiphon review**, round 1 (iteration 1): no open findings.\n\nA human approval is still required because:\n");
        comment.ShouldContain($"- {ReviewSummaryRenderer.Literal(ExternalContractReason)}");
        writes.Where(w => w.GetProperty("kind").GetString() == "status").Select(w => w.GetProperty("summary").GetString())
            .ShouldContain(s => s!.StartsWith("antiphon/approval: pending (Human approval: ") && s.Contains("external contract"));
    }

    /// <summary>
    /// GitHub #135: the empty-bodied bot comment. An authored summary of only <c>{{findings}}</c> (no public run link) renders
    /// nothing on a round whose only news is the fix check, which used to post a review with an empty body. Now nothing is
    /// posted, the step says why, and the run goes on to the bot approval.
    /// </summary>
    [Test]
    public async Task A_publish_summary_that_renders_empty_is_never_posted_as_an_empty_review()
    {
        const int number = 13503;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var templates = factory.Services.GetRequiredService<IOptions<ReviewDecisionSettings>>().Value.StateTemplates;
        var publicBaseUrl = settings.PublicBaseUrl;
        using var client = factory.CreateClient();
        try
        {
            settings.PublicBaseUrl = null;
            templates["publish"] = "{{findings}}";

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");
            pr.Read(p => p.Reviews.ShouldHaveSingleItem()).Body.ShouldStartWith("Findings:");

            factory.Decisions.Categorise(externalContract: 0.1).Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var run = await WaitForGateAsync(client, id, "MergeGate");

            var publish = Node(run, 2, "publish");
            publish.GetProperty("status").GetString().ShouldBe("Succeeded");
            publish.GetProperty("summary").GetString()!.ShouldContain("not posted (empty summary)");
            publish.GetProperty("summary").GetString()!.ShouldContain("rendered empty");
            (await FindingsAsync(client, id))["F1"].GetProperty("status").GetString().ShouldBe("Fixed");
            pr.Read(p => p.Reviews.Count).ShouldBe(1, "round 2 has nothing to say in a review");
            pr.Read(p => p.Reviews.ToList()).ShouldAllBe(r => !string.IsNullOrWhiteSpace(r.Body));
            pr.Read(p => p.ConversationReplies.ToList()).ShouldAllBe(r => !string.IsNullOrWhiteSpace(r));
            pr.Read(p => p.ApprovalBodies.ToList()).ShouldAllBe(b => !string.IsNullOrWhiteSpace(b));
            pr.Read(p => p.Approvals.ToList()).ShouldBe([FixedHeadSha], "the clean round is still bot-approved");
        }
        finally
        {
            settings.PublicBaseUrl = publicBaseUrl;
            templates.Remove("publish");
        }
    }
}
