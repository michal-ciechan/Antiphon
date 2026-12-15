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

    /// <summary>
    /// GitHub #294 (CARD-2525): an eval with <c>repeats: 2</c> under <c>use</c> samples each repeat: from eval start through the
    /// executor's node step, repeat 2's calls miss with keys of their own that carry an <c>evalRepeat</c> component, and a second
    /// run of the same eval replays both repeats from the cache.
    /// </summary>
    [Test]
    public async Task Each_eval_repeat_past_the_first_misses_with_its_own_key_and_a_rerun_of_the_eval_replays_every_repeat()
    {
        const int number = 2945;
        // A title of its own keeps this case's keys apart from another case's run of the same diff (see the replay test above).
        factory.Host.Open(number, "Release the lease after the save (eval repeat samples)", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewModelCacheSettings>>().Value;
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        root.Write("repeats", "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """);

        async Task<Dictionary<int, JsonElement>> EvalAsync()
        {
            using var started = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "repeats", modelCache = "use", repeats = 2 });
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
            var runs = new Dictionary<int, JsonElement>();
            foreach (var c in (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cases").EnumerateArray())
                runs[c.GetProperty("repeat").GetInt32()] = await WaitForAsync(client, c.GetProperty("runId").GetString()!, "Closed");
            runs.Keys.Order().ShouldBe([1, 2]);
            return runs;
        }

        static JsonElement Reviewer(JsonElement run) => run.GetProperty("nodes").EnumerateArray()
            .Last(n => n.GetProperty("nodeId").GetString() == "reviewer" && n.GetProperty("itemKey").GetString() == "correctness");
        static string? Key(JsonElement node) => node.GetProperty("cacheKey").GetString();
        // GitHub #136: the execution's cache lookup, with its key manifest and, for a miss, the components it differs in.
        async Task<JsonElement> CacheAsync(JsonElement run, JsonElement node) =>
            await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{run.GetProperty("id").GetString()}/nodes/{node.GetProperty("id").GetString()}/cache");
        async Task<List<(string? Name, string? Label)>> ManifestAsync(JsonElement run, JsonElement node) =>
            (await CacheAsync(run, node)).GetProperty("manifest").EnumerateArray()
            .Select(c => (c.GetProperty("name").GetString(), c.GetProperty("label").GetString())).ToList();
        async Task ShouldHitAsync(JsonElement run, JsonElement node, string because)
        {
            if (node.GetProperty("cacheStatus").GetString() == "hit")
                return;
            var lookup = await CacheAsync(run, node);
            node.GetProperty("cacheStatus").GetString().ShouldBe("hit",
                $"{because}; {lookup.GetProperty("reason").GetString()}; differences {lookup.GetProperty("differences")}");
        }

        try
        {
            settings.Mode = ReviewModelCacheModes.Eval;
            settings.Epoch = "e2e-" + Guid.NewGuid().ToString("N");

            var first = await EvalAsync();
            foreach (var (repeat, run) in first)
            {
                run.GetProperty("eval").GetProperty("repeat").GetInt32().ShouldBe(repeat);
                Node(run, 1, "categorise").GetProperty("cacheStatus").GetString().ShouldBe("miss", $"repeat {repeat} samples categorise");
                Reviewer(run).GetProperty("cacheStatus").GetString().ShouldBe("miss", $"repeat {repeat} runs its own reviewer session");
            }

            foreach (var (name, pick) in new (string, Func<JsonElement, JsonElement>)[] { ("categorise", r => Node(r, 1, "categorise")), ("reviewer", Reviewer) })
            {
                var one = pick(first[1]);
                var two = pick(first[2]);
                Key(one)!.Length.ShouldBe(64);
                Key(two).ShouldNotBe(Key(one), $"repeat 2's {name} call is its own cache entry, not repeat 1's");
                (await ManifestAsync(first[1], one)).ShouldNotContain(c => c.Name == "evalRepeat", $"repeat 1's {name} key is the usual one");
                (await ManifestAsync(first[2], two)).ShouldContain(c => c.Name == "evalRepeat" && c.Label == "2", $"repeat 2's {name} key names its repeat");
            }

            var reviewerCalls = factory.Reviewer.Requests.Count;
            var again = await EvalAsync();
            foreach (var repeat in new[] { 1, 2 })
            {
                var categorise = Node(again[repeat], 1, "categorise");
                await ShouldHitAsync(again[repeat], categorise, $"a rerun of the eval replays repeat {repeat}'s categorise");
                Key(categorise).ShouldBe(Key(Node(first[repeat], 1, "categorise")));
                categorise.GetProperty("costUsd").GetDecimal().ShouldBe(0m);
                var reviewer = Reviewer(again[repeat]);
                await ShouldHitAsync(again[repeat], reviewer, $"a rerun of the eval replays repeat {repeat}'s reviewer");
                Key(reviewer).ShouldBe(Key(Reviewer(first[repeat])));
            }

            factory.Reviewer.Requests.Count.ShouldBe(reviewerCalls, "the rerun of the eval ran no reviewer session");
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
