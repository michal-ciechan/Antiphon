using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review.Cache;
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
    /// GitHub #294: an eval start previews what the model-call cache will serve, from each case's latest earlier run, and
    /// <c>modelCacheRefresh</c> re-samples only the named nodes: after one eval, a preview under <c>use</c> expects every step to hit,
    /// one with <c>modelCacheRefresh: [reviewer]</c> expects only the reviewer to miss, and that start replays categorise and calls the
    /// reviewer again under the same key. A case with no earlier run is counted apart; with the cache off nothing hits.
    /// </summary>
    [Test]
    public async Task An_eval_preview_counts_the_steps_the_cache_serves_and_refresh_nodes_resample_only_those_nodes()
    {
        const int number = 2946;
        factory.Host.Open(number, "Release the lease after the save (eval cache preview)", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewModelCacheSettings>>().Value;
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        root.Write("preview", "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """);
        // A case never run: the preview counts it apart and estimates nothing for it.
        root.Write("preview", "unrun", """
            host: GitHub
            repo: acme/widgets
            prNumber: 2947
            """);

        async Task<JsonElement> PreviewAsync(object request)
        {
            using var response = await client.PostAsJsonAsync("/api/review-evals/runs?preview=true", request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<(JsonElement Started, JsonElement Run)> EvalAsync(object request)
        {
            using var started = await client.PostAsJsonAsync("/api/review-evals/runs", request);
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
            var body = await started.Content.ReadFromJsonAsync<JsonElement>();
            var runId = body.GetProperty("cases").EnumerateArray().Single().GetProperty("runId").GetString()!;
            return (body, await WaitForAsync(client, runId, "Closed"));
        }

        static Dictionary<string, JsonElement> Nodes(JsonElement cache) =>
            cache.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("node").GetString()!);
        static JsonElement Reviewer(JsonElement run) => run.GetProperty("nodes").EnumerateArray()
            .Last(n => n.GetProperty("nodeId").GetString() == "reviewer" && n.GetProperty("itemKey").GetString() == "correctness");

        try
        {
            settings.Mode = ReviewModelCacheModes.Eval;
            settings.Epoch = "e2e-" + Guid.NewGuid().ToString("N");

            var before = (await PreviewAsync(new { suite = "preview", cases = new[] { "lease" } })).GetProperty("cache");
            before.GetProperty("runsWithoutHistory").GetInt32().ShouldBe(1, "no earlier run of the case");
            before.GetProperty("steps").GetInt32().ShouldBe(0);

            var (_, first) = await EvalAsync(new { suite = "preview", cases = new[] { "lease" }, modelCache = "use" });
            Reviewer(first).GetProperty("cacheStatus").GetString().ShouldBe("miss");

            var preview = await PreviewAsync(new { suite = "preview", modelCache = "use" });
            preview.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("case").GetString()).Order().ShouldBe(["lease", "unrun"]);
            var cache = preview.GetProperty("cache");
            cache.GetProperty("cacheOn").GetBoolean().ShouldBeTrue();
            cache.GetProperty("runs").GetInt32().ShouldBe(2);
            cache.GetProperty("runsWithoutHistory").GetInt32().ShouldBe(1, "the unrun case has no earlier run");
            var steps = cache.GetProperty("steps").GetInt32();
            steps.ShouldBeGreaterThan(1);
            cache.GetProperty("expectedHits").GetInt32().ShouldBe(steps, "every step of the lease case's last run is still cached");
            cache.GetProperty("expectedMisses").GetInt32().ShouldBe(0);
            Nodes(cache).Keys.ShouldContain("categorise");
            Nodes(cache)["reviewer"].GetProperty("hits").GetInt32().ShouldBe(1);

            var refreshing = new { suite = "preview", cases = new[] { "lease" }, modelCache = "use", modelCacheRefresh = new[] { "reviewer" } };
            var resample = (await PreviewAsync(refreshing)).GetProperty("cache");
            resample.GetProperty("refreshNodes").EnumerateArray().Select(n => n.GetString()).ShouldBe(["reviewer"]);
            var reviewerNode = Nodes(resample)["reviewer"];
            reviewerNode.GetProperty("directive").GetString().ShouldBe("refresh");
            reviewerNode.GetProperty("misses").GetInt32().ShouldBe(1);
            Nodes(resample)["categorise"].GetProperty("directive").GetString().ShouldBe("use");
            Nodes(resample)["categorise"].GetProperty("misses").GetInt32().ShouldBe(0);
            resample.GetProperty("expectedMisses").GetInt32().ShouldBe(1, "only the reviewer is sampled again");
            resample.GetProperty("expectedHits").GetInt32().ShouldBe(steps - 1);

            var reviewerCalls = factory.Reviewer.Requests.Count;
            var (started, again) = await EvalAsync(refreshing);
            started.GetProperty("cache").GetProperty("expectedMisses").GetInt32().ShouldBe(1, "the start answers what its preview said");
            Node(again, 1, "categorise").GetProperty("cacheStatus").GetString().ShouldBe("hit", "a node not named keeps replaying");
            Reviewer(again).GetProperty("cacheStatus").GetString().ShouldBe("miss", "the reviewer is refreshed");
            Reviewer(again).GetProperty("cacheKey").GetString().ShouldBe(Reviewer(first).GetProperty("cacheKey").GetString());
            factory.Reviewer.Requests.Count.ShouldBe(reviewerCalls + 1, "the refreshed reviewer ran its session again");

            using var refused = await client.PostAsJsonAsync("/api/review-evals/runs?preview=true",
                new { suite = "preview", modelCacheRefresh = new[] { "not a node" } });
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await refused.Content.ReadAsStringAsync());
            (await refused.Content.ReadAsStringAsync()).ShouldContain("modelCacheRefresh lists at most 20 workflow node ids");

            // GitHub #294 follow-up: each run carries the engine build that made it; runs of another build count as misses.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var leaseRuns = db.ReviewRuns.Where(r => r.EvalSuite == "preview" && r.EvalCase == "lease");
                (await leaseRuns.Select(r => r.EngineVersion).Distinct().ToListAsync()).ShouldBe([ReviewEngineVersion.Current]);
                await leaseRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.EngineVersion, "0123456789ab"));
            }

            var upgraded = (await PreviewAsync(new { suite = "preview", cases = new[] { "lease" }, modelCache = "use" })).GetProperty("cache");
            upgraded.GetProperty("engineVersion").GetString().ShouldBe(ReviewEngineVersion.Current);
            upgraded.GetProperty("runsByOtherEngine").GetInt32().ShouldBe(1);
            upgraded.GetProperty("expectedHits").GetInt32().ShouldBe(0, "an upgrade changes the request text, so nothing is expected to hit");
            upgraded.GetProperty("stepsByOtherEngine").GetInt32().ShouldBe(upgraded.GetProperty("steps").GetInt32());
            upgraded.GetProperty("warning").GetString()!.ShouldContain("made by another review engine build (0123456789ab)");

            settings.Mode = ReviewModelCacheModes.Off;
            var off = (await PreviewAsync(new { suite = "preview", cases = new[] { "lease" } })).GetProperty("cache");
            off.GetProperty("cacheOn").GetBoolean().ShouldBeFalse();
            off.GetProperty("expectedHits").GetInt32().ShouldBe(0, "with the cache off every step is paid for");
        }
        finally
        {
            settings.Mode = ReviewModelCacheModes.Off;
            settings.Epoch = "1";
        }
    }
}
