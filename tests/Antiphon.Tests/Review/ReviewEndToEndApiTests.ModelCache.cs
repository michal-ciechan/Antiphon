using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #118: with <c>Review:ModelCache:Mode = eval</c>, a second dry run of the same PR is served from the cache: its
    /// decisions and reviewer record a hit with what they saved and spend nothing, and the reviewer is not run again. A
    /// run created with <c>modelCache: bypass</c> makes every call and records it as bypassed; an unknown directive is a 422.
    /// </summary>
    [Test]
    public async Task A_replayed_dry_run_is_served_from_the_model_cache_and_records_hits_and_savings()
    {
        const int number = 181;
        // The cache key has no PR number or repo, only the content: a title of its own keeps another case's run of the same
        // diff, still going on the shared host while this case sets the eval epoch, from storing this case's answers first.
        factory.Host.Open(number, "Release the lease after the save (model cache replay)", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewModelCacheSettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            settings.Mode = ReviewModelCacheModes.Eval;
            settings.Epoch = "e2e-" + Guid.NewGuid().ToString("N");

            using var refused = await client.PostAsJsonAsync("/api/review-runs",
                new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true, modelCache = "force" });
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await refused.Content.ReadAsStringAsync());
            (await refused.Content.ReadAsStringAsync()).ShouldContain("modelCache must be one of use, refresh, bypass");

            var first = await DryRunAsync(client, number, null);
            var categorise = Node(first, 1, "categorise");
            categorise.GetProperty("cacheStatus").GetString().ShouldBe("miss");
            categorise.GetProperty("cacheKey").GetString()!.Length.ShouldBe(64);
            var firstCost = categorise.GetProperty("costUsd").GetDecimal();
            firstCost.ShouldBeGreaterThan(0m);
            var reviewerCalls = factory.Reviewer.Requests.Count;
            reviewerCalls.ShouldBeGreaterThan(0);

            var second = await DryRunAsync(client, number, null);
            var replayed = Node(second, 1, "categorise");
            replayed.GetProperty("cacheStatus").GetString().ShouldBe("hit");
            replayed.GetProperty("cacheKey").GetString().ShouldBe(categorise.GetProperty("cacheKey").GetString());
            replayed.GetProperty("costUsd").GetDecimal().ShouldBe(0m);
            replayed.GetProperty("cacheSavedUsd").GetDecimal().ShouldBe(firstCost);
            var reviewer = second.GetProperty("nodes").EnumerateArray()
                .Single(n => n.GetProperty("nodeId").GetString() == "reviewer" && n.GetProperty("itemKey").GetString() == "correctness");
            reviewer.GetProperty("cacheStatus").GetString().ShouldBe("hit");
            reviewer.GetProperty("costUsd").GetDecimal().ShouldBe(0m);
            reviewer.GetProperty("cacheSavedUsd").GetDecimal().ShouldBe(0.02m);
            factory.Reviewer.Requests.Count.ShouldBe(reviewerCalls, "the reviewer session was served from the cache");
            // GitHub #150: the verify prompt carries no run id, so verify is served from the cache too.
            var verify = Node(first, 1, "verify");
            verify.GetProperty("cacheStatus").GetString().ShouldBe("miss");
            var replayedVerify = Node(second, 1, "verify");
            replayedVerify.GetProperty("cacheStatus").GetString().ShouldBe("hit");
            replayedVerify.GetProperty("cacheKey").GetString().ShouldBe(verify.GetProperty("cacheKey").GetString());
            replayedVerify.GetProperty("costUsd").GetDecimal().ShouldBe(0m);
            second.GetProperty("cacheSavedUsd").GetDecimal().ShouldBeGreaterThan(0m);
            (await FindingsAsync(client, second.GetProperty("id").GetString()!)).Values.ShouldHaveSingleItem();

            // GitHub #181 follow-up: the final prompts view lists every hit (categorise included) as a cache hit with the run that made
            // its answer; the scripted models keep no call record, so the reviewer's prompt is rebuilt from its own pack.
            var prompts = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{second.GetProperty("id").GetString()}/prompts");
            var listed = prompts.GetProperty("prompts").EnumerateArray().GroupBy(p => p.GetProperty("key").GetString()!).ToDictionary(g => g.Key, g => g.Last());
            foreach (var key in new[] { "categorise", "reviewer/correctness", "verify" })
            {
                listed.ShouldContainKey(key, prompts.ToString());
                listed[key].GetProperty("source").GetString().ShouldBe("cache-hit");
                listed[key].GetProperty("cacheOrigin").GetProperty("runId").GetString().ShouldBe(first.GetProperty("id").GetString());
            }

            listed["reviewer/correctness"].GetProperty("cacheOrigin").GetProperty("promptFrom").GetString().ShouldBe("reconstructed");
            listed["categorise"].GetProperty("problems")[0].GetString()!.ShouldContain($"prompt from run {first.GetProperty("id").GetString()}");

            var bypassed = await DryRunAsync(client, number, "bypass");
            bypassed.GetProperty("modelCache").GetString().ShouldBe("bypass");
            Node(bypassed, 1, "categorise").GetProperty("cacheStatus").GetString().ShouldBe("bypassed");
            Node(bypassed, 1, "categorise").GetProperty("costUsd").GetDecimal().ShouldBe(firstCost);
            factory.Reviewer.Requests.Count.ShouldBeGreaterThan(reviewerCalls);
        }
        finally
        {
            settings.Mode = ReviewModelCacheModes.Off;
            settings.Epoch = "1";
        }
    }

    private static async Task<JsonElement> DryRunAsync(HttpClient client, int number, string? modelCache)
    {
        // GitHub #209: the replays are repeated dry runs on the same head, so each one asks for a new run explicitly.
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true, modelCache, newRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        return await WaitForAsync(client, id, "Closed");
    }
}
