using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #336: a finding escalated to the disputed findings gate and then dismissed from its page leaves the gate at once: the
    /// response marks it settled (dismissed, by lee) and, as the last finding on it, closes the gate as superseded. No sync needed.
    /// </summary>
    [Test]
    public async Task GH336_dismissing_a_listed_finding_from_its_page_settles_it_on_the_gate_at_once_and_closes_the_gate()
    {
        const int number = 3361;
        var (client, poller, id, _) = await DisputableRunAsync(number);
        factory.Host.Threads[number] = [DisputeThread("T3361", "c1", "33611")];
        await PassAsync(poller);
        var gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldNotBe("Done");

        var f1 = await FindingAsync(client, id, "F1");
        using (var dismiss = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "lee",
            new { action = "Dismiss", reasonCategory = "AcceptedRisk", text = "Fine for this release." }))
        using (var dismissed = await client.SendAsync(dismiss))
            dismissed.EnsureSuccessStatusCode();

        gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldBe("Done");
        gate.GetProperty("reasons").EnumerateArray().Last().GetString().ShouldBe("superseded: every disputed finding on it was settled");
        var reason = gate.GetProperty("reasonDetails").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "disputed-finding");
        (reason.GetProperty("findingKey").GetString(), reason.GetProperty("settled").GetString(), reason.GetProperty("settledBy").GetString())
            .ShouldBe(("F1", "dismissed", "lee"));

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #336: the escalated finding's thread is resolved on GitHub by lee. The next sync accepts the finding with an event that
    /// says who resolved it, and the gate shows it settled by lee and closes as superseded.
    /// </summary>
    [Test]
    public async Task GH336_a_resolved_thread_settles_a_listed_finding_with_an_event_saying_who_resolved_it()
    {
        const int number = 3362;
        var (client, poller, id, _) = await DisputableRunAsync(number);
        factory.Host.Threads[number] = [DisputeThread("T3362", "c1", "33621")];
        await PassAsync(poller);
        (await DisputedGateAsync(client, id)).GetProperty("status").GetString().ShouldNotBe("Done");

        factory.Host.Threads[number] = [DisputeThread("T3362", "c1", "33621") with { IsResolved = true, ResolvedBy = "lee" }];
        await PassAsync(poller);

        var f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Accepted");
        var evt = f1.GetProperty("events").EnumerateArray().Last();
        (evt.GetProperty("actorLogin").GetString(), evt.GetProperty("text").GetString()).ShouldBe(("lee",
            "The thread was resolved on GitHub by lee, so the finding is accepted and its dispute settled. (code host thread T3362 resolved)"));
        var gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldBe("Done");
        var reason = gate.GetProperty("reasonDetails").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "disputed-finding");
        (reason.GetProperty("settled").GetString(), reason.GetProperty("settledBy").GetString()).ShouldBe(("accepted", "lee"));

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #336: two findings on one disputed findings gate, decided opposite ways in one decision: lee agrees with the author on F1
    /// (dismissed) and with the review on F2 (kept open). Each outcome is on its finding's reason, by lee.
    /// </summary>
    [Test]
    public async Task GH336_two_findings_on_one_gate_are_decided_opposite_ways()
    {
        const int number = 3363;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0006", "major", 0.8, "tests/LeaseTests.cs", "public class LeaseTests { }", "The test class has no test",
                "Add a test that saves and asserts the release."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        var comments = pr.Read(p => p.Reviews[0].Comments.ToList());
        string CommentOf(string key) => $"c{comments.FindIndex(c => c.Body.StartsWith($"**{key} ·", StringComparison.Ordinal)) + 1}";
        factory.Host.Threads[number] = [DisputeThread("T33631", CommentOf("F1"), "336311"), DisputeThread("T33632", CommentOf("F2"), "336321")];
        await PassAsync(poller);
        var gate = await DisputedGateAsync(client, id);
        gate.GetProperty("reasonDetails").EnumerateArray().Select(r => r.GetProperty("findingKey").GetString()).Order().ShouldBe(["F1", "F2"]);

        using (var decide = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/decision", "lee",
            new { decision = "Close", findings = new Dictionary<string, string> { ["F1"] = "Approve", ["F2"] = "AnotherRound" } }))
        using (var decided = await client.SendAsync(decide))
            decided.EnsureSuccessStatusCode();

        (await FindingAsync(client, id, "F1")).GetProperty("status").GetString().ShouldBe("Dismissed");
        (await FindingAsync(client, id, "F2")).GetProperty("status").GetString().ShouldBe("Open");
        gate = await DisputedGateAsync(client, id);
        gate.GetProperty("status").GetString().ShouldBe("Done");
        gate.GetProperty("reasonDetails").EnumerateArray().Where(r => r.GetProperty("kind").GetString() == "disputed-finding")
            .Select(r => (r.GetProperty("findingKey").GetString(), r.GetProperty("settled").GetString(), r.GetProperty("settledBy").GetString()))
            .OrderBy(r => r.Item1).ShouldBe([("F1", "upheld", "lee"), ("F2", "kept", "lee")]);

        using (var unknown = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/decision", "lee",
            new { decision = "Close", findings = new Dictionary<string, string> { ["F9"] = "Approve" } }))
        using (var refused = await client.SendAsync(unknown))
            ((int)refused.StatusCode).ShouldBeGreaterThanOrEqualTo(400, "a decided gate, or a key it does not list, is refused");

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    private static CodeHostReviewThread DisputeThread(string threadId, string commentId, string replyId) =>
        new(threadId, IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
        [
            new CodeHostThreadComment(commentId, "antiphon-bot", "**F** finding", DateTime.UtcNow.AddMinutes(-3), null),
            new CodeHostThreadComment(replyId, "dana", "This is by design: the flush is synchronous.", DateTime.UtcNow, null),
        ]);

    private static async Task<JsonElement> DisputedGateAsync(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("gates").EnumerateArray()
            .Single(g => g.GetProperty("kind").GetString() == "DisputedFindings");
}
