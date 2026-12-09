using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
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
    private const string SlideAnswer = """
        {"summary":{"headline":"The lock is released even when the save throws","why":"A finally now owns the release","whyLabel":"inferred",
          "points":[],"risk":{"level":"low","reason":"one method"}}}
        """;

    /// <summary>
    /// GitHub #218 (lazy, the default): a completed run makes no deck call; the first open makes exactly one call that returns every slide;
    /// reopening, and a second viewer's open at the same head and prompt version, are served from the cache with no call. Regenerating one
    /// slide makes one call, keeps the other slides and both versions, and the deck total is the deck's call plus the regeneration. After
    /// the head moves the deck is stale, still opens, and the next open (not the push) generates a new one.
    /// </summary>
    [Test]
    public async Task C218_Lazy_deck_generates_on_first_open_once_serves_the_cache_regenerates_one_slide_and_goes_stale_on_a_new_head()
    {
        var candidate = PublishCandidate("A", "The lock is released before the flush", 13) with { Check = "SEED-0004" };
        int DeckCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains(ReviewDeckBuilder.RequestMarker));
        int SlideCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains(ReviewDeckBuilder.SlideRequestMarker));
        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(
            request.Instructions.Contains(ReviewDeckBuilder.RequestMarker)
                ? new CompletionResult(DeckAnswer, new DecisionUsage(900, 300), 0.002m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                : request.Instructions.Contains(ReviewDeckBuilder.SlideRequestMarker)
                    ? new CompletionResult(SlideAnswer, new DecisionUsage(400, 100), 0.0005m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                    : null);
        try
        {
            factory.Host.Open(21801, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var (decks, slides) = (DeckCalls(), SlideCalls());
            var id = await WalkPublishAsync(21801, PublishGraph(new Dictionary<string, object?>()),
            [
                Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([candidate], [], [])),
                Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput([candidate.Cid], [], true)),
            ]);
            DeckCalls().ShouldBe(decks, "a completed lazy run makes no deck model call");

            using var client = factory.CreateClient();
            var list = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            list.GetProperty("state").GetString().ShouldBe("none");
            list.GetProperty("generation").GetProperty("mode").GetString().ShouldBe("lazy");
            list.GetProperty("generation").GetProperty("source").GetString().ShouldBe("default");

            // First open: exactly one generation call, every slide.
            var opened = await OpenAsync(client, id, null);
            opened.GetProperty("cached").GetBoolean().ShouldBeFalse();
            opened.GetProperty("modelCalls").GetInt32().ShouldBe(1);
            DeckCalls().ShouldBe(decks + 1);
            var deck = opened.GetProperty("deck");
            var deckId = deck.GetProperty("id").GetString()!;
            deck.GetProperty("source").GetString().ShouldBe("lazy");
            deck.GetProperty("promptVersion").GetString().ShouldBe(ReviewDeckBuilder.PromptVersion);
            (deck.GetProperty("inputTokens").GetInt64(), deck.GetProperty("outputTokens").GetInt64()).ShouldBe((900L, 300L));
            deck.GetProperty("costUsd").GetDecimal().ShouldBe(0.002m);
            var before = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{deckId}");
            before.GetProperty("story").GetProperty("slides").GetArrayLength().ShouldBe(deck.GetProperty("slides").GetInt32());

            // Reopening, and a second viewer at the same head and prompt version: from the cache, no call.
            (await OpenAsync(client, id, null)).GetProperty("cached").GetBoolean().ShouldBeTrue();
            var second = await OpenAsync(client, id, "lee");
            second.GetProperty("cached").GetBoolean().ShouldBeTrue();
            second.GetProperty("modelCalls").GetInt32().ShouldBe(0);
            second.GetProperty("deck").GetProperty("id").GetString().ShouldBe(deckId);
            DeckCalls().ShouldBe(decks + 1);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks")).GetProperty("state").GetString().ShouldBe("ready");

            // Regenerate slide 1 (the change): one slide call, the other slides unchanged, both versions kept, the total adds up.
            using var regenerated = await client.PostAsync($"/api/review-runs/{id}/decks/{deckId}/slides/1/regenerate", null);
            regenerated.StatusCode.ShouldBe(HttpStatusCode.OK, await regenerated.Content.ReadAsStringAsync());
            var result = await regenerated.Content.ReadFromJsonAsync<JsonElement>();
            SlideCalls().ShouldBe(slides + 1);
            DeckCalls().ShouldBe(decks + 1, "a slide call is not a deck call");
            var version = result.GetProperty("version");
            (version.GetProperty("version").GetInt32(), version.GetProperty("costUsd").GetDecimal()).ShouldBe((2, 0.0005m));
            (version.GetProperty("inputTokens").GetInt64(), version.GetProperty("outputTokens").GetInt64()).ShouldBe((400L, 100L));
            var after = result.GetProperty("deck");
            var oldSlides = before.GetProperty("story").GetProperty("slides").EnumerateArray().Select(s => s.GetRawText()).ToList();
            var newSlides = after.GetProperty("story").GetProperty("slides").EnumerateArray().Select(s => s.GetRawText()).ToList();
            newSlides.Count.ShouldBe(oldSlides.Count);
            newSlides[0].ShouldContain("The lock is released even when the save throws");
            newSlides.Skip(1).ShouldBe(oldSlides.Skip(1), "regenerating one slide leaves every other slide unchanged");
            ReviewDeckSchema.Validate(after.GetProperty("story")).ShouldBeEmpty();
            after.GetProperty("slideVersions").EnumerateArray().Select(v => v.GetProperty("version").GetInt32()).ShouldBe([1, 2]);
            var summary = after.GetProperty("deck");
            summary.GetProperty("regenerationCostUsd").GetDecimal().ShouldBe(0.0005m);
            summary.GetProperty("totalCostUsd").GetDecimal().ShouldBe(0.0025m, "the deck total is the deck's call plus its regenerations");

            // A code-written slide (the test plan, the last one) cannot be regenerated.
            using var codeSlide = await client.PostAsync($"/api/review-runs/{id}/decks/{deckId}/slides/{newSlides.Count}/regenerate", null);
            codeSlide.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            SlideCalls().ShouldBe(slides + 1);

            // A push moves the head: the deck is stale, still opens labelled with its SHA, and only the next open regenerates.
            const string pushed = "cccccccccccccccccccccccccccccccccccccccc";
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.Where(i => i.RunId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.HeadSha, pushed));
            var stale = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            stale.GetProperty("state").GetString().ShouldBe("stale");
            var old = stale.GetProperty("decks").EnumerateArray().ShouldHaveSingleItem();
            old.GetProperty("stale").GetBoolean().ShouldBeTrue();
            old.GetProperty("staleReason").GetString()!.ShouldContain(HeadSha[..7]);
            DeckCalls().ShouldBe(decks + 1, "a push does not regenerate the deck");
            using (var oldDeck = await client.GetAsync($"/api/review-runs/{id}/decks/{deckId}"))
                oldDeck.StatusCode.ShouldBe(HttpStatusCode.OK, "a stale deck stays readable");
            var reopened = await OpenAsync(client, id, null);
            reopened.GetProperty("cached").GetBoolean().ShouldBeFalse();
            reopened.GetProperty("deck").GetProperty("headSha").GetString().ShouldBe(pushed);
            DeckCalls().ShouldBe(decks + 2);
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    /// <summary>
    /// GitHub #218: <c>auto</c> writes the deck when the run publishes (its call is in the publish execution); <c>never</c> makes no deck call
    /// even with the deck node, and refuses opening, generation and the download; a viewer's <c>never</c> hides decks for them, and their
    /// <c>lazy</c> cannot lift the policy's <c>never</c>; <c>auto</c> is refused as a preference.
    /// </summary>
    [Test]
    public async Task C218_Deck_generation_auto_writes_at_publish_and_never_refuses_every_deck_route()
    {
        var candidate = PublishCandidate("A", "The lock is released before the flush", 13) with { Check = "SEED-0004" };
        List<Antiphon.Server.Domain.Entities.ReviewNodeExecution> Rows() =>
        [
            Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([candidate], [], [])),
            Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput([candidate.Cid], [], true)),
        ];
        int DeckCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains(ReviewDeckBuilder.RequestMarker));
        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(
            request.Instructions.Contains(ReviewDeckBuilder.RequestMarker)
                ? new CompletionResult(DeckAnswer, new DecisionUsage(900, 300), 0.002m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                : null);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var original = policy.Deck;
        try
        {
            using var client = factory.CreateClient();

            // auto: the deck exists before anyone opens it, and the publish execution carries its call.
            policy.Deck = new ReviewDeckPolicySettings { Generation = ReviewDeckGenerationMode.Auto };
            factory.Host.Open(21802, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var calls = DeckCalls();
            var auto = await WalkPublishAsync(21802, PublishGraph(new Dictionary<string, object?>()), Rows());
            DeckCalls().ShouldBe(calls + 1);
            await using (var reader = factory.Services.CreateAsyncScope())
            {
                var publish = await reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                    .SingleAsync(n => n.RunId == auto && n.NodeId == "publish");
                publish.Status.ShouldBe(ReviewNodeStatus.Succeeded, publish.Summary);
                publish.Summary!.ShouldContain("Deck written");
            }
            var autoList = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{auto}/decks");
            autoList.GetProperty("state").GetString().ShouldBe("ready");
            autoList.GetProperty("generation").GetProperty("mode").GetString().ShouldBe("auto");
            autoList.GetProperty("decks").EnumerateArray().ShouldHaveSingleItem().GetProperty("source").GetString().ShouldBe("auto");
            (await OpenAsync(client, auto, null)).GetProperty("cached").GetBoolean().ShouldBeTrue();
            DeckCalls().ShouldBe(calls + 1);

            // never: no call even with the deck node; open, generate and the download are refused.
            policy.Deck = new ReviewDeckPolicySettings { Generation = ReviewDeckGenerationMode.Never };
            factory.Host.Open(21803, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var never = await WalkPublishAsync(21803, DeckGraph(), Rows());
            DeckCalls().ShouldBe(calls + 1, "never makes no deck call, even with the deck node");
            await using (var reader = factory.Services.CreateAsyncScope())
                (await reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                    .SingleAsync(n => n.RunId == never && n.NodeId == "deck")).Summary!.ShouldContain("No deck written");
            var neverList = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{never}/decks");
            neverList.GetProperty("state").GetString().ShouldBe("disabled");
            using (var open = await client.PostAsync($"/api/review-runs/{never}/decks/open", null))
                open.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            using (var generate = await client.PostAsJsonAsync($"/api/review-runs/{never}/decks", new { focus = (string?)null }))
                generate.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var autoDeck = autoList.GetProperty("decks")[0].GetProperty("id").GetString();
            using (var download = await client.GetAsync($"/api/review-runs/{auto}/decks/{autoDeck}/download"))
                download.StatusCode.ShouldBe(HttpStatusCode.Conflict, "under never the download is absent too");

            // A viewer's lazy cannot lift the policy's never; their never hides decks when the policy is lazy; auto is refused.
            using (var put = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences", "pat", new { deckGeneration = "lazy" })))
                put.StatusCode.ShouldBe(HttpStatusCode.OK);
            using (var open = await client.SendAsync(Request(HttpMethod.Post, $"/api/review-runs/{never}/decks/open", "pat", new { })))
                open.StatusCode.ShouldBe(HttpStatusCode.Conflict, "a user's lazy cannot override the policy's never");
            policy.Deck = null;
            using (var put = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences", "pat", new { deckGeneration = "never" })))
                put.StatusCode.ShouldBe(HttpStatusCode.OK);
            using (var mine = await client.SendAsync(Request(HttpMethod.Get, $"/api/review-runs/{auto}/decks", "pat", new { })))
            {
                var mineList = await mine.Content.ReadFromJsonAsync<JsonElement>();
                mineList.GetProperty("state").GetString().ShouldBe("disabled");
                mineList.GetProperty("generation").GetProperty("source").GetString().ShouldBe("user");
            }
            using (var put = await client.SendAsync(Request(HttpMethod.Put, "/api/review-preferences", "pat", new { deckGeneration = "auto" })))
                put.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        finally
        {
            policy.Deck = original;
            factory.Completions.Prompted = null;
        }
    }

    private async Task<JsonElement> OpenAsync(HttpClient client, Guid runId, string? viewer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/review-runs/{runId}/decks/open");
        if (viewer is not null)
            request.Headers.Add(ReviewViewer.HeaderName, viewer);
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
