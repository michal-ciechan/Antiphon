using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string ReleaseDeckAnswer = """
        {"summary":{"headline":"Ship the lease fix","why":"The lock leaked when the save threw","whyLabel":"documented","points":[],
          "risk":{"level":"low","reason":"one method"}},
         "rollout":[{"text":"Deploy the service; no migration","label":"inferred"}],
         "config":[{"text":"No setting changes","label":"verified"}],
         "rollback":[{"text":"Revert the commit; no data changes","label":"inferred"}],
         "watch":[{"text":"Lock wait time on the lease dashboard","label":"inferred"}],
         "contracts":[]}
        """;

    private const string SummaryCardAnswer = """
        {"summary":{"headline":"The lease lock is released after every save","why":"A finally owns the release","whyLabel":"inferred",
          "points":[{"text":"One method","label":"inferred"},{"text":"`_lock.Release` runs even when the save throws","label":"verified"}],
          "risk":{"level":"low","reason":"small"}}}
        """;

    private const string GatewayDiff = """
        diff --git a/src/Gateway.cs b/src/Gateway.cs
        --- a/src/Gateway.cs
        +++ b/src/Gateway.cs
        @@ -5,3 +5,4 @@ public sealed class Gateway
             public Task Call(CancellationToken ct)
             {
        +        return _lease.SaveAsync(ct);
             }
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> GatewayFiles = [new("src/Gateway.cs", CodeHostFileStatus.Modified, 1, 0)];

    private const string LinkedDeckAnswer = """
        {"summary":{"headline":"Release the lease and call it from the gateway","why":"The writer and the caller change together","whyLabel":"documented",
          "points":[],"risk":{"level":"low","reason":"small"}},
         "flows":[{"title":"Gateway to lease","nodes":[
            {"id":"gw","label":"Gateway.Call","state":"changed","repo":"acme/gateway","symbol":"_lease.SaveAsync","hunks":["p2-h1"],"path":"src/Gateway.cs","line":7},
            {"id":"lease","label":"Lease.SaveAsync","state":"changed","repo":"acme/widgets","symbol":"SaveAsync","hunks":["p1-h1"],"path":"src/Lease.cs","line":12}],
           "edges":[{"from":"gw","to":"lease","state":"same"}]}],
         "steps":[{"pr":"acme/widgets#21911","text":"Ship the lease fix first","label":"inferred"},
                  {"pr":"acme/gateway#21912","text":"Then the gateway call","label":"inferred"}],
         "questions":[{"level":"minor","body":"Does the gateway wait for the save?","ask":"Is the call awaited?","label":"inferred",
            "refs":[{"repo":"acme/gateway","path":"src/Gateway.cs","line":7},{"repo":"acme/widgets","path":"src/Gateway.cs","line":7}]}],
         "rollout":[]}
        """;

    private const string RangeDeckAnswer = """
        {"summary":{"headline":"Lease fix and retry overrides","why":"Two fixes ship together","whyLabel":"documented","points":[],
          "risk":{"level":"low","reason":"small"}},
         "areas":[{"area":"src","text":"The lease releases its lock","label":"inferred"}],
         "rollout":[{"text":"Deploy as one release","label":"inferred"}],
         "rollback":[{"text":"Redeploy v219.0","label":"inferred"}],
         "watch":[{"text":"Lock wait time","label":"inferred"}]}
        """;

    private static CompletionResult? DeckKindAnswer(CompletionRequest request, CompletionOptions options)
    {
        string? text = null;
        if (request.Instructions.Contains(ReviewDeckMulti.MultiRequestMarker))
            text = request.Instructions.Contains("kind release over a ref range") ? RangeDeckAnswer : LinkedDeckAnswer;
        else if (request.Instructions.Contains("of kind release") || request.Inputs.Any(i => i.Name == "deck.kind" && i.Body.Contains("release")))
            text = ReleaseDeckAnswer;
        else if (request.Instructions.Contains("of kind summary card") || request.Inputs.Any(i => i.Name == "deck.kind" && i.Body.Contains("summary card")))
            text = SummaryCardAnswer;
        else if (request.Instructions.Contains(ReviewDeckBuilder.RequestMarker))
            text = DeckAnswer;
        return text is null ? null
            : new CompletionResult(text, new DecisionUsage(500, 200), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model));
    }

    private int DeckModelCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains(ReviewDeckBuilder.RequestMarker));

    /// <summary>
    /// GitHub #219: one PR gets a reviewer deck, a release (operations) deck and a one-slide summary card, each with its own outline, its
    /// own stored artifact and URL and its own cache key; each is lazy (the run makes no deck call; each kind's first open makes one); the
    /// run page lists every kind with its state; with <c>deck.commentCard</c> the PR comment links the summary card with a short preview;
    /// a push makes the release deck stale and its next open is an incremental update of it.
    /// </summary>
    [Test]
    public async Task C219_Reviewer_release_and_summary_decks_of_one_pr_each_have_their_own_artifact_url_and_cache_and_the_comment_links_the_card()
    {
        var candidate = PublishCandidate("A", "The lock is released before the flush", 13) with { Check = "SEED-0004" };
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var (originalDeck, originalUrl) = (policy.Deck, settings.PublicBaseUrl);
        factory.Completions.Prompted = (request, options, _) => Task.FromResult(DeckKindAnswer(request, options));
        try
        {
            // Whole decks per kind (GitHub #218's outline-first open is covered in DeckLazy).
            policy.Deck = new ReviewDeckPolicySettings { CommentCard = true, PerSlide = false };
            settings.PublicBaseUrl = "https://antiphon.test";
            var pr = factory.Host.Open(21901, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var calls = DeckModelCalls();
            var id = await WalkPublishAsync(21901, PublishGraph(new Dictionary<string, object?>()), DeckPublishRows(candidate));
            DeckModelCalls().ShouldBe(calls, "every kind is lazy: the run makes no deck call, the comment's card link opens it later");

            // The PR comment links the summary card, opened lazily, with a short preview.
            await using (var reader = factory.Services.CreateAsyncScope())
            {
                var publish = await reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                    .SingleAsync(n => n.RunId == id && n.NodeId == "publish");
                var body = Receipt(pr, ReviewWalk.Output<PublishOutput>(publish).ShouldNotBeNull()).Review.Body;
                body.ShouldContain($"{FixtureRunLink(id)} · [Summary card](<https://antiphon.test/reviews/{id:D}/decks/current?kind=summary>): ");
                body.ShouldContain("risk.");
            }

            using var client = factory.CreateClient();
            var list = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            var kinds = list.GetProperty("kinds").EnumerateArray().ToDictionary(k => k.GetProperty("kind").GetString()!);
            kinds.Keys.ShouldBe(["reviewer", "release", "summary", "linked", "release-range", "finding"]);
            kinds.Values.ShouldAllBe(k => k.GetProperty("state").GetString() == "none");
            kinds["release"].GetProperty("outline").EnumerateArray().Select(o => o.GetString()).ShouldBe(
                ["The change", "Rollout", "Configuration", "Rollback", "Watch after release", "Post-release tests"]);
            kinds["summary"].GetProperty("openPath").GetString().ShouldBe($"/reviews/{id:D}/decks/current?kind=summary");

            // GitHub #374: "What it does" waits for a deck and never makes one.
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/about")).GetProperty("lines").GetArrayLength().ShouldBe(0);
            DeckModelCalls().ShouldBe(calls);

            // Each kind's first open makes one call and stores its own deck with its own URL.
            var reviewer = (await OpenKindAsync(client, id, null)).GetProperty("deck");
            var release = await OpenKindAsync(client, id, "release");
            release.GetProperty("cached").GetBoolean().ShouldBeFalse();
            var summary = (await OpenKindAsync(client, id, "summary")).GetProperty("deck");
            DeckModelCalls().ShouldBe(calls + 3);
            var releaseDeck = release.GetProperty("deck");
            (releaseDeck.GetProperty("kind").GetString(), summary.GetProperty("kind").GetString()).ShouldBe(("release", "summary"));
            releaseDeck.GetProperty("promptVersion").GetString().ShouldBe(ReviewDeckKinds.PromptVersionOf("release"));
            new[] { reviewer, releaseDeck, summary }.Select(d => d.GetProperty("id").GetString()).Distinct().Count().ShouldBe(3);
            new[] { reviewer, releaseDeck, summary }.Select(d => d.GetProperty("standalonePath").GetString()).Distinct().Count().ShouldBe(3,
                "each deck has its own URL");
            (await OpenKindAsync(client, id, "release")).GetProperty("cached").GetBoolean().ShouldBeTrue("each kind has its own cache key");
            DeckModelCalls().ShouldBe(calls + 3);

            var releaseDetail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{releaseDeck.GetProperty("id").GetString()}");
            ReviewDeckSchema.Validate(releaseDetail.GetProperty("story")).ShouldBeEmpty();
            releaseDetail.GetProperty("story").GetProperty("kind").GetString().ShouldBe("release");
            releaseDetail.GetProperty("story").GetProperty("slides").EnumerateArray().Select(s => s.GetProperty("kicker").GetString()).ShouldBe(
                ["The change", "Rollout", "Configuration", "Rollback", "Watch after release", "Post-release tests"]);
            releaseDetail.GetProperty("story").GetRawText().ShouldContain("Lock wait time on the lease dashboard");
            var card = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{summary.GetProperty("id").GetString()}");
            card.GetProperty("story").GetProperty("slides").EnumerateArray().ShouldHaveSingleItem().GetProperty("kicker").GetString().ShouldBe("Summary card");
            ReviewDeckSchema.Validate(card.GetProperty("story")).ShouldBeEmpty();

            var about = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/about");
            about.GetProperty("current").GetBoolean().ShouldBeTrue();
            var line = about.GetProperty("lines").EnumerateArray().ShouldHaveSingleItem("the point without a source is left out");
            line.GetProperty("text").GetString().ShouldBe("`_lock.Release` runs even when the save throws");
            line.GetProperty("source").GetProperty("url").GetString().ShouldNotBeNull().ShouldContain($"/blob/{HeadSha}/src/Lease.cs#L");
            DeckModelCalls().ShouldBe(calls + 3);

            var listed = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            listed.GetProperty("decks").GetArrayLength().ShouldBe(3);
            listed.GetProperty("state").GetString().ShouldBe("ready");
            var ready = listed.GetProperty("kinds").EnumerateArray().Where(k => k.GetProperty("scope").GetString() == "pr").ToList();
            ready.ShouldAllBe(k => k.GetProperty("state").GetString() == "ready");
            ready.Single(k => k.GetProperty("kind").GetString() == "summary").GetProperty("currentDeckId").GetString()
                .ShouldBe(summary.GetProperty("id").GetString());

            // A push: the release deck is stale; its next open updates it from the previous deck (incremental), its own kind only.
            const string pushed = "dddddddddddddddddddddddddddddddddddddddd";
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.Where(i => i.RunId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.HeadSha, pushed));
            var stale = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            stale.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "release").GetProperty("state").GetString()
                .ShouldBe("stale");
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/about")).GetProperty("current").GetBoolean().ShouldBeFalse();
            var updated = (await OpenKindAsync(client, id, "release")).GetProperty("deck");
            (updated.GetProperty("kind").GetString(), updated.GetProperty("headSha").GetString(), updated.GetProperty("updateMode").GetString())
                .ShouldBe(("release", pushed, "incremental"));
            updated.GetProperty("previousDeckId").GetString().ShouldBe(releaseDeck.GetProperty("id").GetString());
        }
        finally
        {
            policy.Deck = originalDeck;
            settings.PublicBaseUrl = originalUrl;
            factory.Completions.Prompted = null;
        }
    }

    /// <summary>
    /// GitHub #219: a linked change over two PRs in two repos (named, then found again through the shared ticket key) shows both PRs with
    /// their pinned head SHAs, one flow across the repos and each PR's step in the rollout; its file:line references carry their repo and
    /// resolve in that repo's diff (a path of the other repo is dropped). The same PRs at the same heads are served from the cache; the
    /// member PR's run page lists the deck; a push to either PR marks the deck stale, and the next request updates it.
    /// </summary>
    [Test]
    public async Task C219_Linked_change_over_two_repos_pins_both_heads_resolves_refs_in_each_repo_and_goes_stale_when_one_moves()
    {
        factory.Completions.Prompted = (request, options, _) => Task.FromResult(DeckKindAnswer(request, options));
        try
        {
            List<ReviewNodeExecution> Rows() =>
            [
                Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([], [], [])),
                Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput([], [], true)),
            ];
            const string gatewayHead = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
            factory.Host.Open(21911, "LEASE-21911 Release the lease", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            factory.Host.Open(21912, "LEASE-21911 Call the lease from the gateway", "lee", BaseSha, gatewayHead, GatewayFiles, GatewayDiff);
            // The owner's run carries its own repository key (DeckRepositoryKey).
            var widgets = await WalkPublishAsync(21911, PublishGraph(new Dictionary<string, object?>()), Rows(), arrange: r =>
            {
                r.Subject.Title = "LEASE-21911 Release the lease";
                r.Subject.ProviderRepositoryKey = DeckRepositoryKey(21911);
            });
            var gateway = await WalkPublishAsync(21912, PublishGraph(new Dictionary<string, object?>()), Rows(), arrange: r =>
            {
                r.Subject.Repo = "acme/gateway";
                r.Subject.Title = "LEASE-21911 Call the lease from the gateway";
                r.Subject.HeadSha = gatewayHead;
                r.Iterations[0].HeadSha = gatewayHead;
            });

            using var client = factory.CreateClient();
            var calls = DeckModelCalls();
            using var made = await client.PostAsJsonAsync($"/api/review-runs/{widgets}/decks/multi", new { kind = "linked", prs = new[] { "acme/gateway#21912" } });
            made.StatusCode.ShouldBe(HttpStatusCode.Created, await made.Content.ReadAsStringAsync());
            var opened = await made.Content.ReadFromJsonAsync<JsonElement>();
            (opened.GetProperty("cached").GetBoolean(), opened.GetProperty("modelCalls").GetInt32()).ShouldBe((false, 1));
            DeckModelCalls().ShouldBe(calls + 1);
            var deck = opened.GetProperty("deck");
            deck.GetProperty("kind").GetString().ShouldBe("linked");
            deck.GetProperty("members").EnumerateArray().Select(m => (m.GetProperty("repo").GetString(), m.GetProperty("prNumber").GetInt32(),
                m.GetProperty("headSha").GetString())).ShouldBe([("acme/widgets", 21911, HeadSha), ("acme/gateway", 21912, gatewayHead)]);
            var deckId = deck.GetProperty("id").GetString()!;

            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{widgets}/decks/{deckId}");
            var story = detail.GetProperty("story");
            ReviewDeckSchema.Validate(story).ShouldBeEmpty();
            story.GetProperty("prs").EnumerateArray().Select(p => (p.GetProperty("repo").GetString(), p.GetProperty("headSha").GetString()))
                .ShouldBe([("acme/widgets", HeadSha), ("acme/gateway", gatewayHead)], "both PRs at their pinned head SHAs");
            var blocks = story.GetProperty("slides").EnumerateArray().SelectMany(s => s.GetProperty("columns").EnumerateArray().SelectMany(c => c.EnumerateArray())).ToList();
            var flow = blocks.Single(b => b.GetProperty("type").GetString() == "flow");
            var gw = flow.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "gw");
            gw.GetProperty("ref").GetProperty("repo").GetString().ShouldBe("acme/gateway");
            gw.GetProperty("ref").GetProperty("inDiff").GetBoolean().ShouldBeTrue("src/Gateway.cs:7 is in the gateway PR's diff");
            gw.GetProperty("hunks").EnumerateArray().Select(h => h.GetString()).ShouldBe(["p2-h1"]);
            var question = blocks.Single(b => b.GetProperty("type").GetString() == "question" && b.GetProperty("source").GetString() == "model");
            question.GetProperty("refs").EnumerateArray().Select(r => (r.GetProperty("repo").GetString(), r.GetProperty("path").GetString(), r.GetProperty("line").GetInt32()))
                .ShouldBe([("acme/gateway", "src/Gateway.cs", 7)], "a reference resolves in its own repo; the same path in the other repo is dropped");
            var rows = blocks.Single(b => b.GetProperty("type").GetString() == "prs").GetProperty("rows").EnumerateArray().ToList();
            rows.Select(r => r.GetProperty("step").GetString()).ShouldBe(["step 1: Ship the lease fix first", "step 2: Then the gateway call"]);
            detail.GetProperty("hunks").GetProperty("files").EnumerateArray().Select(f => (f.GetProperty("repo").GetString(), f.GetProperty("path").GetString()))
                .ShouldContain(("acme/gateway", "src/Gateway.cs"));

            // The same PRs at the same heads: from the cache; found again through the shared ticket key with nothing named.
            using (var again = await client.PostAsJsonAsync($"/api/review-runs/{widgets}/decks/multi", new { kind = "linked" }))
            {
                again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
                var cached = await again.Content.ReadFromJsonAsync<JsonElement>();
                (cached.GetProperty("cached").GetBoolean(), cached.GetProperty("deck").GetProperty("id").GetString()).ShouldBe((true, deckId));
            }

            DeckModelCalls().ShouldBe(calls + 1);

            // The member PR's run page lists the deck.
            var memberList = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{gateway}/decks");
            memberList.GetProperty("decks").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ShouldContain(deckId);

            // A push to the gateway PR marks the deck stale (naming it); the next request updates the deck.
            const string moved = "ffffffffffffffffffffffffffffffffffffffff";
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.Where(i => i.RunId == gateway)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.HeadSha, moved));
            var stale = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{widgets}/decks")).GetProperty("decks").EnumerateArray()
                .Single(d => d.GetProperty("id").GetString() == deckId);
            stale.GetProperty("stale").GetBoolean().ShouldBeTrue();
            stale.GetProperty("staleReason").GetString()!.ShouldContain("acme/gateway#21912 moved from eeeeeee to fffffff");
            stale.GetProperty("members").EnumerateArray().Single(m => m.GetProperty("repo").GetString() == "acme/gateway").GetProperty("moved").GetBoolean()
                .ShouldBeTrue();
            using var update = await client.PostAsJsonAsync($"/api/review-runs/{widgets}/decks/multi", new { kind = "linked", prs = new[] { "acme/gateway#21912" } });
            update.StatusCode.ShouldBe(HttpStatusCode.Created, await update.Content.ReadAsStringAsync());
            var next = (await update.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deck");
            (next.GetProperty("updateMode").GetString(), next.GetProperty("previousDeckId").GetString()).ShouldBe(("incremental", deckId));
            next.GetProperty("stale").GetBoolean().ShouldBeFalse();
            next.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("headSha").GetString()).ShouldBe([HeadSha, moved]);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    /// <summary>
    /// GitHub #219: a release deck over a ref range lists every PR merged between the two refs (a merge commit and a squash merge; a PR
    /// with no review run is listed with an unknown risk), grouped by area with each one's risk badge and test status, and a push to one of
    /// them marks the deck stale.
    /// </summary>
    [Test]
    public async Task C219_Release_deck_over_a_ref_range_lists_every_merged_pr_by_area_and_a_push_marks_it_stale()
    {
        factory.Completions.Prompted = (request, options, _) => Task.FromResult(DeckKindAnswer(request, options));
        try
        {
            factory.Host.Open(21921, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var id = await WalkPublishAsync(21921, PublishGraph(new Dictionary<string, object?>()),
            [
                Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([], [], [])),
                Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput([], [], true)),
            ], arrange: r => r.Subject.ProviderRepositoryKey = DeckRepositoryKey(21921));
            factory.Host.RangeCommits[("acme/widgets", "v219.0", "v219.1")] =
            [
                new CodeHostCommit("c1", [], "Merge pull request #21921 from acme/fix-lease\n\nRelease the lease"),
                new CodeHostCommit("c2", ["c1"], "Add retry overrides (#21922)"),
                new CodeHostCommit("c3", ["c2"], "chore: bump the version"),
            ];

            using var client = factory.CreateClient();
            using var made = await client.PostAsJsonAsync($"/api/review-runs/{id}/decks/multi", new { kind = "release-range", fromRef = "v219.0", toRef = "v219.1" });
            made.StatusCode.ShouldBe(HttpStatusCode.Created, await made.Content.ReadAsStringAsync());
            var deck = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deck");
            deck.GetProperty("kind").GetString().ShouldBe("release-range");
            deck.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("prNumber").GetInt32()).ShouldBe([21921, 21922]);
            var deckId = deck.GetProperty("id").GetString()!;

            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{deckId}");
            ReviewDeckSchema.Validate(detail.GetProperty("story")).ShouldBeEmpty();
            var prsSlide = detail.GetProperty("story").GetProperty("slides").EnumerateArray().Single(s => s.GetProperty("kicker").GetString() == "Pull requests");
            prsSlide.GetProperty("title").GetString().ShouldBe("Merged between v219.0 and v219.1, by area");
            var groups = prsSlide.GetProperty("columns")[0].EnumerateArray().Where(b => b.GetProperty("type").GetString() == "prs").ToList();
            groups.Select(g => g.GetProperty("title").GetString()).ShouldBe(["src", "unknown"]);
            var reviewed = groups[0].GetProperty("rows").EnumerateArray().ShouldHaveSingleItem();
            (reviewed.GetProperty("number").GetInt32(), reviewed.GetProperty("risk").GetString(), reviewed.GetProperty("testsTone").GetString())
                .ShouldBe((21921, "low", "ok"));
            reviewed.GetProperty("tests").GetString()!.ShouldEndWith("tests in the PR");
            var unreviewed = groups[1].GetProperty("rows").EnumerateArray().ShouldHaveSingleItem();
            (unreviewed.GetProperty("number").GetInt32(), unreviewed.GetProperty("title").GetString(), unreviewed.GetProperty("risk").GetString(),
                unreviewed.GetProperty("tests").GetString()).ShouldBe((21922, "Add retry overrides (#21922)", "unknown", "no review run"));

            // A push to a PR of the range marks the deck stale.
            const string pushed = "9999999999999999999999999999999999999999";
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.Where(i => i.RunId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.HeadSha, pushed));
            var stale = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks")).GetProperty("decks").EnumerateArray()
                .Single(d => d.GetProperty("id").GetString() == deckId);
            stale.GetProperty("stale").GetBoolean().ShouldBeTrue();
            stale.GetProperty("staleReason").GetString()!.ShouldContain("acme/widgets#21921 moved");

            // An unknown kind, and a range with nothing merged, are refused.
            using (var bad = await client.PostAsJsonAsync($"/api/review-runs/{id}/decks/multi", new { kind = "reviewer" }))
                bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var empty = await client.PostAsJsonAsync($"/api/review-runs/{id}/decks/multi", new { kind = "release-range", fromRef = "v0", toRef = "v0.1" }))
                empty.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    private async Task<JsonElement> OpenKindAsync(HttpClient client, Guid runId, string? kind)
    {
        using var response = await client.PostAsync($"/api/review-runs/{runId}/decks/open{(kind is null ? "" : $"?kind={kind}")}", null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>
    /// A repository key of the deck test's own, so its members resolve by key. Other tests in this shared host store acme/widgets subjects
    /// with a repository identity (the owners test does, and the open-run and stats tests did), and next to those a keyless acme/widgets run looks like a reused name
    /// that a deck leaves out: the decks then failed whenever they ran after one of those tests.
    /// </summary>
    private static string DeckRepositoryKey(int number) => $"https://github.example/api/v3/|{number}";
}
