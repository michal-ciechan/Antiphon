using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #209: a live run that approved and was closed blocks a second run on the same head (409 naming it); newRun starts one, and its
    /// bot-approve sees the bot's approval on the code host, posts no second one and records which run approved.
    /// </summary>
    [Test]
    public async Task A_second_run_on_an_approved_head_needs_newRun_and_never_approves_twice()
    {
        const int number = 209;
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.OfflineButCategorise();
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var first = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForGateAsync(client, first, "MergeGate");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
        using (var closed = await client.PostAsJsonAsync($"/api/review-runs/{first}/close", new { reason = "done here" }))
            closed.StatusCode.ShouldBe(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync());

        using var refused = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("code").GetString().ShouldBe("review_run_exists_for_head");
        problem.GetProperty("existingRunId").GetString().ShouldBe(first);
        problem.GetProperty("existingOutcome").GetString().ShouldBe("Closed");
        problem.GetProperty("headSha").GetString().ShouldBe(HeadSha);

        // A dry run on the same head is refused too: the live run posted its outcome.
        using var dry = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        dry.StatusCode.ShouldBe(HttpStatusCode.Conflict, await dry.Content.ReadAsStringAsync());

        using var again = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, newRun = true });
        again.StatusCode.ShouldBe(HttpStatusCode.Created, await again.Content.ReadAsStringAsync());
        var second = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        second.ShouldNotBe(first);
        var run = await WaitForGateAsync(client, second, "MergeGate");
        Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldContain($"already approved at {HeadSha} by run {first}");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "the head was approved once, by the first run");
    }

    /// <summary>
    /// GitHub #209: a repeated dry run on the same head needs newRun; a dry run published with its approval counts as a live outcome, so a
    /// live run is refused too, and the newRun live run does not approve the head again.
    /// </summary>
    [Test]
    public async Task A_published_dry_run_blocks_a_live_run_on_its_head_and_a_repeated_dry_run_needs_newRun()
    {
        const int number = 210;
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.OfflineButCategorise();
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var dryId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var dryRun = await WaitForAsync(client, dryId, "Closed");
        dryRun.GetProperty("dryRunWrites").EnumerateArray().ShouldContain(w => w.GetProperty("kind").GetString() == "approve");

        using var repeated = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        repeated.StatusCode.ShouldBe(HttpStatusCode.Conflict, await repeated.Content.ReadAsStringAsync());
        var problem = await repeated.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("existingRunId").GetString().ShouldBe(dryId);
        problem.GetProperty("existingDryRun").GetBoolean().ShouldBeTrue();

        using var published = await client.PostAsync($"/api/review-runs/{dryId}/publish-dry-run?approve=true", null);
        published.StatusCode.ShouldBe(HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);

        using var live = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        live.StatusCode.ShouldBe(HttpStatusCode.Conflict, await live.Content.ReadAsStringAsync());
        (await live.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("existingOutcome").GetString()!.ShouldStartWith("dry run, published");

        using var forced = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, newRun = true });
        forced.StatusCode.ShouldBe(HttpStatusCode.Created, await forced.Content.ReadAsStringAsync());
        var liveId = (await forced.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForGateAsync(client, liveId, "MergeGate");
        Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldContain($"already approved at {HeadSha} by run {dryId}");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "the published dry run's approval is the only one");
    }
}
