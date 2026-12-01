using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #88: "publish now" posts a dry run's recorded review as recorded, maps its comments to the findings, refuses a
    /// second publish, and refuses a recording whose head has moved.
    /// </summary>
    [Test]
    public async Task Publishing_a_dry_run_posts_the_recorded_review_once_and_refuses_a_stale_one()
    {
        const int number = 125;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        pr.Read(p => p.Reviews.Count).ShouldBe(0);

        using var published = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
        published.StatusCode.ShouldBe(HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
        (review.CommitSha, review.Comments.ShouldHaveSingleItem().Body).ShouldSatisfyAllConditions(
            r => r.CommitSha.ShouldBe(HeadSha), r => r.Body.ShouldContain("Released before the save"));
        (await FindingsAsync(client, id))["F1"].GetProperty("externalThreadUrl").GetString().ShouldNotBeNull("the thread is the finding's now");
        var run = await published.Content.ReadFromJsonAsync<JsonElement>();
        run.GetProperty("dryRunWrites").EnumerateArray().Last().GetProperty("kind").GetString().ShouldBe("published");

        using var again = await client.PostAsync($"/api/review-runs/{id}/publish-dry-run", null);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_published");

        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        using var created2 = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        var stale = (await created2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, stale, "AwaitingFixes");
        pr.Push(new string('d', 40), [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        using var refused = await client.PostAsync($"/api/review-runs/{stale}/publish-dry-run", null);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("review_dry_run_stale");
    }
}
