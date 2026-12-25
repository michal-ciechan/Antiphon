using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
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
    private const string FindingDeckAnswer = """
        {"summary":{"headline":"The lock is released before the flush","why":"A second writer can take the lease mid-save","whyLabel":"inferred",
          "points":[],"risk":{"level":"medium","reason":"every save"}},
         "flows":[{"title":"Save now","nodes":[
            {"id":"save","label":"Lease.SaveAsync","state":"same","symbol":"SaveAsync","hunks":["h1"],"path":"src/Lease.cs","line":10},
            {"id":"release","label":"Release the lock","state":"same","symbol":"_lock.Release","hunks":["h1"],"path":"src/Lease.cs","line":13}],
           "edges":[{"from":"save","to":"release","state":"same"}]}],
         "asks":[{"id":"q1","ask":"Can the release wait until the flush completes?"}],
         "questions":[]}
        """;

    private int FindingDeckCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains("of kind finding"));

    /// <summary>
    /// GitHub #317: <c>POST /decks/open?kind=finding&amp;finding=F1</c> writes the deck for one finding with one call (lazy: the run made
    /// none): the claim, the path, the evidence hunk at its line, what verify checked and the question for the author. The same finding at
    /// the same head and lines is served from the cache (by key in any case, or by id); moved lines write a new deck; an unknown finding is
    /// 404, a missing one 400; its slides are not regenerated one by one; finding decks set to never are refused.
    /// </summary>
    [Test]
    public async Task C317_A_findings_deck_is_written_once_per_head_and_lines_and_explains_the_claim_the_evidence_and_verify()
    {
        var candidate = PublishCandidate("A", "The lock is released before the flush", 13) with { Check = "SEED-0004" };
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var originalDeck = policy.Deck;
        factory.Completions.Prompted = (request, options, _) => Task.FromResult(request.Instructions.Contains("of kind finding")
            ? new CompletionResult(FindingDeckAnswer, new DecisionUsage(500, 200), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
            : null);
        try
        {
            policy.Deck = null;
            factory.Host.Open(21951, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var calls = FindingDeckCalls();
            var verify = new VerifyOutput([candidate.Cid], [], true)
            {
                Assessments = new Dictionary<string, ReviewVerification> { [candidate.Cid] = new(0.82, 0.6, "The release runs before SaveChanges returns.", "A lost write.") },
            };
            var id = await WalkPublishAsync(21951, PublishGraph(new Dictionary<string, object?>()),
            [
                DeckCategorise(), DeckSelect(),
                Producer("collate", ReviewNodeKind.Join, 3, new CollateOutput([candidate], [], [])),
                Producer("verify", ReviewNodeKind.Completion, 4, verify),
            ]);
            FindingDeckCalls().ShouldBe(calls, "finding decks are lazy: written when first opened");

            using var client = factory.CreateClient();
            var opened = await OpenFindingAsync(client, id, "F1");
            opened.GetProperty("cached").GetBoolean().ShouldBeFalse();
            var deck = opened.GetProperty("deck");
            (deck.GetProperty("kind").GetString(), deck.GetProperty("stale").GetBoolean()).ShouldBe(("finding", false));
            deck.GetProperty("title").GetString()!.ShouldStartWith("F1: The lock is released before the flush (acme/widgets#21951 at ");
            deck.GetProperty("promptVersion").GetString().ShouldBe(ReviewDeckKinds.PromptVersionOf("finding"));
            FindingDeckCalls().ShouldBe(calls + 1);
            var request = factory.Completions.Requests.Last(r => r.Instructions.Contains("of kind finding"));
            request.Inputs.Single(i => i.Name == "deck.finding").Body.ShouldContain("F1 [major] check SEED-0004");

            var deckId = deck.GetProperty("id").GetString();
            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{deckId}");
            var story = detail.GetProperty("story");
            ReviewDeckSchema.Validate(story).ShouldBeEmpty();
            story.GetProperty("kind").GetString().ShouldBe("finding");
            story.GetProperty("slides").EnumerateArray().Select(s => s.GetProperty("kicker").GetString())
                .ShouldBe(["The finding", "Call path", "Evidence", "What verify checked", "Questions"]);
            var raw = story.GetRawText();
            raw.ShouldContain("Facts 0.82");
            raw.ShouldContain("The release runs before SaveChanges returns.");
            raw.ShouldContain("src/Lease.cs:13: the line the finding is on.");
            raw.ShouldContain("Can the release wait until the flush completes?");

            // The same finding at the same head and lines: from the cache, by key in any case or by id.
            (await OpenFindingAsync(client, id, "f1")).GetProperty("cached").GetBoolean().ShouldBeTrue();
            Guid findingId;
            await using (var scope = factory.Services.CreateAsyncScope())
                findingId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewFindings.Where(f => f.RunId == id && f.Key == "F1")
                    .Select(f => f.Id).SingleAsync();
            (await OpenFindingAsync(client, id, findingId.ToString())).GetProperty("deck").GetProperty("id").GetString().ShouldBe(deckId);
            FindingDeckCalls().ShouldBe(calls + 1);

            // Unknown and missing findings; no slide-by-slide regeneration.
            using (var unknown = await client.PostAsync($"/api/review-runs/{id}/decks/open?kind=finding&finding=F9", null))
                unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            using (var missing = await client.PostAsync($"/api/review-runs/{id}/decks/open?kind=finding", null))
                missing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var regenerate = await client.PostAsync($"/api/review-runs/{id}/decks/{deckId}/slides/2/regenerate", null))
                regenerate.StatusCode.ShouldBe(HttpStatusCode.Conflict);

            // The run's deck list shows the finding deck and the kind (its own scope, not a per-PR kind).
            var list = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            list.GetProperty("decks").EnumerateArray().ShouldHaveSingleItem().GetProperty("kind").GetString().ShouldBe("finding");
            list.GetProperty("state").GetString().ShouldBe("none", "a finding deck is not the run's reviewer deck");
            var kind = list.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == "finding");
            (kind.GetProperty("scope").GetString(), kind.GetProperty("state").GetString()).ShouldBe(("finding", "ready"));

            // The finding's lines move: the next open writes a new deck.
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewFindings.Where(f => f.Id == findingId)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.LineStart, 12));
            var moved = await OpenFindingAsync(client, id, "F1");
            moved.GetProperty("cached").GetBoolean().ShouldBeFalse();
            moved.GetProperty("deck").GetProperty("id").GetString().ShouldNotBe(deckId);
            FindingDeckCalls().ShouldBe(calls + 2);

            // deck.kinds.finding never: refused, no call.
            policy.Deck = new ReviewDeckPolicySettings { Kinds = new Dictionary<string, string> { ["finding"] = "never" } };
            using (var off = await client.PostAsync($"/api/review-runs/{id}/decks/open?kind=finding&finding=F1", null))
                off.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            FindingDeckCalls().ShouldBe(calls + 2);
        }
        finally
        {
            policy.Deck = originalDeck;
            factory.Completions.Prompted = null;
        }
    }

    private static async Task<JsonElement> OpenFindingAsync(HttpClient client, Guid runId, string finding)
    {
        using var response = await client.PostAsync($"/api/review-runs/{runId}/decks/open?kind=finding&finding={Uri.EscapeDataString(finding)}", null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
