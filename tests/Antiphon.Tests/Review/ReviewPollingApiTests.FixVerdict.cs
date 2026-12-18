using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    public async Task GH320_confirm_fixed_settles_an_unconfirmed_verdict_and_the_next_fix_check_leaves_it_alone()
    {
        const int number = 32001;
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await UnconfirmedFixCheckAsync(client, id);

        var f1 = await FindingAsync(client, id, "F1");
        var check = f1.GetProperty("fixCheck");
        check.GetProperty("verdict").GetString().ShouldBe("unverified");
        check.GetProperty("leaning").GetString().ShouldBe("fixed");
        check.GetProperty("confidence").GetDouble().ShouldBe(0.65, 0.001);
        check.GetProperty("threshold").GetDouble().ShouldBe(0.8, 0.001);
        check.GetProperty("head").GetString().ShouldBe(HeadSha);
        check.GetProperty("canDecide").GetBoolean().ShouldBeTrue();

        using (var decided = await client.PostAsJsonAsync($"/api/review-findings/{f1.GetProperty("id").GetString()}/fix-verdict", new { decision = "fixed" }))
        {
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
            var body = await decided.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("status").GetString().ShouldBe("Fixed");
            body.GetProperty("fixCheck").GetProperty("decision").GetString().ShouldBe("fixed");
            body.GetProperty("fixCheck").GetProperty("canDecide").GetBoolean().ShouldBeFalse();
        }

        // Finding sync posts the person's confirmation and resolves the thread, as for a bot's Fixed.
        var confirmation = await WaitForPersonEventSyncedAsync(client, id, "F1", "Fixed");
        confirmation.GetProperty("text").GetString()!.ShouldStartWith("Confirmed fixed. The fix check at `");
        pr.Read(p => p.Replies.Last().Body).ShouldContain("confirmed this is fixed.");
        pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"]);

        // It is not a claim: the next fix check does not ask about F1 again.
        await AddFindingAsync(id, "F2", ReviewFindingStatus.Open);
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice).Pick("fix_f2", "not-fixed", DecisionQuestionKind.Choice);
        using (var again = await client.PostAsJsonAsync($"/api/review-runs/{id}/fix-check", new { }))
        {
            again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
            var keys = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("verdicts").EnumerateArray()
                .Select(v => v.GetProperty("key").GetString()).ToList();
            keys.ShouldContain("F2");
            keys.ShouldNotContain("F1");
        }
        (await FindingAsync(client, id, "F1")).GetProperty("status").GetString().ShouldBe("Fixed");
    }

    [Test]
    public async Task GH320_still_present_replies_keeps_the_finding_open_and_answers_once()
    {
        const int number = 32002;
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        await UnconfirmedFixCheckAsync(client, id);
        var findingId = (await FindingAsync(client, id, "F1")).GetProperty("id").GetString();

        using (var unknown = await client.PostAsJsonAsync($"/api/review-findings/{findingId}/fix-verdict", new { decision = "maybe" }))
            ((int)unknown.StatusCode).ShouldBeInRange(400, 422);

        using (var decided = await client.PostAsJsonAsync($"/api/review-findings/{findingId}/fix-verdict", new { decision = "present" }))
        {
            decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
            var body = await decided.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("status").GetString().ShouldBe("Open");
            body.GetProperty("fixCheck").GetProperty("decision").GetString().ShouldBe("present");
        }

        var reply = await WaitForPersonEventSyncedAsync(client, id, "F1", "Reply");
        reply.GetProperty("text").GetString()!.ShouldStartWith("Still present. The fix check at `");
        pr.Read(p => p.Replies.Last().Body).ShouldContain("Still present.");
        pr.Read(p => p.Resolved.ToList()).ShouldBeEmpty();

        using var twice = await client.PostAsJsonAsync($"/api/review-findings/{findingId}/fix-verdict", new { decision = "fixed" });
        twice.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await twice.Content.ReadAsStringAsync()).ShouldContain("review_fix_verdict_not_unconfirmed");
        (await FindingAsync(client, id, "F1")).GetProperty("status").GetString().ShouldBe("Open");
    }

    /// <summary>A manual fix check whose answer and escalation both lean fixed below the 0.80 bar.</summary>
    private async Task UnconfirmedFixCheckAsync(HttpClient client, string id)
    {
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice, confidence: 0.65)
            .Pick("fix_cite_f1", "src/Lease.cs:2", DecisionQuestionKind.Choice, confidence: 0.65);
        factory.Reviewer.Reset();
        using var response = await client.PostAsJsonAsync($"/api/review-runs/{id}/fix-check", new { });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var verdict = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("verdicts").EnumerateArray()
            .Single(v => v.GetProperty("key").GetString() == "F1");
        verdict.GetProperty("verdict").GetString().ShouldBe("unverified");
    }

    private static async Task<JsonElement> WaitForPersonEventSyncedAsync(HttpClient client, string id, string key, string action)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var finding = await FindingAsync(client, id, key);
            var evt = finding.GetProperty("events").EnumerateArray().LastOrDefault(e => e.GetProperty("actorLogin").GetString() != ReviewWalk.BotLogin
                && e.GetProperty("action").GetString() == action);
            if (evt.ValueKind == JsonValueKind.Object && evt.GetProperty("syncState").GetString() == "Synced")
                return evt;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Finding {key} of {id} has no synced {action} by a person");
            await Task.Delay(100);
        }
    }
}
