using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #64: a polling pass with nothing to refresh still syncs the PR's threads, and a "by design" reply on Antiphon's
    /// thread disputes the finding (a claim never closes it).
    /// </summary>
    [Test]
    public async Task A_quiet_pass_syncs_threads_and_a_by_design_reply_disputes_the_finding()
    {
        const int number = 310;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();

        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
            [
                new CodeHostThreadComment("c1", "antiphon-bot", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null),
                new CodeHostThreadComment("701", "dana", "This is by design: the flush is synchronous.", DateTime.UtcNow, null),
            ]),
        ];

        await PassAsync(poller);
        var findings = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings")).GetProperty("items").EnumerateArray().ToList();
        var f1 = findings.Single(f => f.GetProperty("key").GetString() == "F1");
        f1.GetProperty("status").GetString().ShouldBe("Disputed");
        f1.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("action").GetString() == "Dispute");

        // The class shares one database: close the run so later passes in other tests do not refresh it.
        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #228: the author's "by design" reply disputes F1, and the sync that records it settles the dispute. The adjudicator gives
    /// no answer here, so it escalates: F1 stays disputed, its thread says so, and the run's DisputedFindings gate lists it. The author
    /// may not decide that gate; lee upholds the dispute, which dismisses F1 with the dispute's reason.
    /// </summary>
    [Test]
    public async Task C228_a_dispute_the_adjudicator_cannot_settle_goes_to_the_disputed_findings_gate_and_a_person_upholds_it()
    {
        const int number = 312;
        var (client, poller, id, _) = await DisputableRunAsync(number);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T312", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
            [
                new CodeHostThreadComment("c1", "antiphon-bot", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null),
                new CodeHostThreadComment("3121", "dana", "This is by design: the flush is synchronous.", DateTime.UtcNow, null),
            ]),
        ];

        await PassAsync(poller);
        var f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Disputed", "escalated: a person decides");
        f1.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("text").GetString()!.StartsWith("Escalated: "));
        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "DisputedFindings");
        var reason = gate.GetProperty("reasonDetails").EnumerateArray().ShouldHaveSingleItem();
        (reason.GetProperty("kind").GetString(), reason.GetProperty("findingKey").GetString()).ShouldBe(("disputed-finding", "F1"));
        var gateId = gate.GetProperty("id").GetString();

        // A second pass finds the dispute settled (escalated) and asks nothing again.
        await PassAsync(poller);
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("gates").EnumerateArray()
            .Count(g => g.GetProperty("kind").GetString() == "DisputedFindings").ShouldBe(1);

        using (var byAuthor = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "dana", new { decision = "Approve" }))
        using (var refused = await client.SendAsync(byAuthor))
            refused.StatusCode.ShouldBe(System.Net.HttpStatusCode.Forbidden, "the author does not settle their own dispute");
        using (var byLee = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/decision", "lee", new { decision = "Approve" }))
        using (var upheld = await client.SendAsync(byLee))
            upheld.EnsureSuccessStatusCode();

        f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Dismissed");
        var dismissal = f1.GetProperty("events").EnumerateArray().Last(e => e.GetProperty("action").GetString() == "Dismiss");
        (dismissal.GetProperty("actorLogin").GetString(), dismissal.GetProperty("reasonCategory").GetString()).ShouldBe(("lee", "ByDesign"));
        dismissal.GetProperty("text").GetString()!.ShouldContain("Dispute upheld on the disputed findings gate by lee");

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #228: PR comment commands on a finding. A collaborator's <c>wontfix</c> is refused (the author's call), the author's
    /// <c>wontfix F1 &lt;reason&gt;</c> dismisses F1 ByDesign with the reason, and each command gets a reply.
    /// </summary>
    [Test]
    public async Task C228_the_authors_wontfix_command_dismisses_a_finding_and_a_collaborators_is_refused()
    {
        const int number = 313;
        var (client, poller, id, pr) = await DisputableRunAsync(number);

        factory.Host.Comment(number, "3131", "lee", "COLLABORATOR", "/antiphon wontfix F1 not worth it");
        await PassAsync(poller);
        (await FindingAsync(client, id, "F1")).GetProperty("status").GetString().ShouldBe("Open");
        pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith("Not applied: Only the pull request's author (dana) may wontfix F1");

        factory.Host.Comment(number, "3132", "dana", "NONE", "/antiphon wontfix F1 the flush is synchronous in this path");
        var repo = await PassAsync(poller);
        repo.CommandsHandled.ShouldBe(1, "the author's finding command is handled even without a trusted association");
        var f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Dismissed");
        var dismissal = f1.GetProperty("events").EnumerateArray().Last(e => e.GetProperty("action").GetString() == "Dismiss");
        (dismissal.GetProperty("actorLogin").GetString(), dismissal.GetProperty("reasonCategory").GetString(), dismissal.GetProperty("text").GetString())
            .ShouldBe(("dana", "ByDesign", "Won't fix: the flush is synchronous in this path"));
        pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith("F1 dismissed by dana: won't fix (the flush is synchronous in this path).");

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>A run of PR <paramref name="number"/> by dana, waiting for fixes with one major finding F1 on src/Lease.cs.</summary>
    private async Task<(HttpClient Client, ReviewPoller Poller, string Id, ScriptedPr Pr)> DisputableRunAsync(int number)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        return (client, poller, id, pr);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string viewer, object body)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add(ReviewViewer.HeaderName, viewer);
        return request;
    }

    [Test]
    public void Reply_wording_maps_to_an_action_and_a_negated_fix_stays_a_reply()
    {
        ReviewThreadSync.Classify("Fixed in abc1234.").ShouldBe(ReviewFindingAction.Fixed);
        ReviewThreadSync.Classify("Done, thanks").ShouldBe(ReviewFindingAction.Fixed);
        ReviewThreadSync.Classify("Not fixed yet, working on it").ShouldBe(ReviewFindingAction.Reply);
        ReviewThreadSync.Classify("This is intended behaviour").ShouldBe(ReviewFindingAction.Dispute);
        ReviewThreadSync.Classify("Won't fix: out of scope").ShouldBe(ReviewFindingAction.Dispute);
        ReviewThreadSync.Classify("Can you explain why?").ShouldBe(ReviewFindingAction.Reply);
    }
}
