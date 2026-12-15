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
    // The PR at its second head: SaveAsync also retries once (src/Lease.cs), the test file is unchanged, and src/Retry.cs is new.
    private const string DeckDiffAtSecondHead = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,4 +10,7 @@ public sealed class Lease
             public async Task SaveAsync(CancellationToken ct)
             {
        -        await _db.SaveChangesAsync(ct);
        +        try { await _db.SaveChangesAsync(ct); }
        +        finally { _lock.Release(); }
        +        _released = true;
        +        await Retry.OnceAsync(ct);
             }
        diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs
        new file mode 100644
        --- /dev/null
        +++ b/tests/LeaseTests.cs
        @@ -0,0 +1,4 @@
        +public class LeaseTests
        +{
        +    [Test] public void Save_releases_the_lock() { }
        +}
        diff --git a/src/Retry.cs b/src/Retry.cs
        new file mode 100644
        --- /dev/null
        +++ b/src/Retry.cs
        @@ -0,0 +1,4 @@
        +public static class Retry
        +{
        +    public static Task OnceAsync(CancellationToken ct) => Task.CompletedTask;
        +}
        """;

    // The change from the first head to the second: one line in src/Lease.cs and the new src/Retry.cs.
    private const string DeckInterdiff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -12,3 +12,4 @@ public sealed class Lease
                 try { await _db.SaveChangesAsync(ct); }
                 finally { _lock.Release(); }
                 _released = true;
        +        await Retry.OnceAsync(ct);
        diff --git a/src/Retry.cs b/src/Retry.cs
        new file mode 100644
        --- /dev/null
        +++ b/src/Retry.cs
        @@ -0,0 +1,4 @@
        +public static class Retry
        +{
        +    public static Task OnceAsync(CancellationToken ct) => Task.CompletedTask;
        +}
        """;

    private const string BackoffSection = """
        diff --git a/src/Backoff.cs b/src/Backoff.cs
        new file mode 100644
        --- /dev/null
        +++ b/src/Backoff.cs
        @@ -0,0 +1,3 @@
        +public static class Backoff
        +{
        +}
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> DeckFilesAtSecondHead =
    [
        new("src/Lease.cs", CodeHostFileStatus.Modified, 4, 1),
        new("tests/LeaseTests.cs", CodeHostFileStatus.Added, 4, 0),
        new("src/Retry.cs", CodeHostFileStatus.Added, 4, 0),
    ];

    // The model's update: flow1 is updated, a flow is added for the new file, every other slide is unchanged (no output for it).
    private const string DeckUpdateAnswer = """
        {"changes":[{"id":"change","change":"unchanged"},{"id":"flow1","change":"updated: SaveAsync now retries once after the release"},
           {"id":"flow2","change":"added"},{"id":"read-first","change":"unchanged"},{"id":"questions","change":"unchanged"},
           {"id":"rollout","change":"unchanged"},{"id":"tests","change":"unchanged"}],
         "flows":[{"id":"flow1","title":"Save path","nodes":[
            {"id":"save","label":"Lease.SaveAsync","state":"changed","symbol":"SaveAsync","hunks":["h1"],"path":"src/Lease.cs","line":12},
            {"id":"retry","label":"Retry once","state":"added","symbol":"Retry.OnceAsync","hunks":["h1"],"path":"src/Lease.cs","line":15}],
           "edges":[{"from":"save","to":"retry","state":"added"}]},
          {"id":"flow2","title":"Retry path","nodes":[
            {"id":"once","label":"Retry.OnceAsync","state":"added","symbol":"OnceAsync","hunks":["h3"],"path":"src/Retry.cs","line":3}],"edges":[]}]}
        """;

    private const string DeckMergeAnswer = """
        {"changes":[{"id":"change","change":"updated: a backoff type joins the retry"},{"id":"rollout","change":"unchanged"}],
         "summary":{"headline":"Release the lease after the save, then retry with backoff","why":"The lock leaked when the save threw",
           "whyLabel":"documented","points":[],"risk":{"level":"low","reason":"two methods"}}}
        """;

    /// <summary>
    /// GitHub #218 follow-up (incremental decks): a second head's deck is an update of the first: one call that gets the latest pack, the
    /// interdiff (only the files changed since the first head) and the previous deck, and answers with a change per slide. Slides it calls
    /// unchanged whose code did not change are carried over byte-for-byte (marked carried from the old SHA), the touched flow is updated
    /// with the model's note, and a flow is added for the new file; the old deck stays readable. After a force push (the old head is not
    /// reachable) the whole diff is sent instead and the update says so. Over deck.budgetChars the update splits into one call per touched
    /// slide group plus a merge call, each call's usage recorded. "Rebuild from scratch" ignores the previous deck, and deck.incremental:
    /// false writes every deck from scratch.
    /// </summary>
    [Test]
    public async Task C218i_Deck_updates_from_the_previous_head_carry_unchanged_slides_fall_back_on_force_push_split_over_budget_and_rebuild()
    {
        var candidate = PublishCandidate("A", "The lock is released before the flush", 13) with { Check = "SEED-0004" };
        List<CompletionRequest> Requests(string marker) => factory.Completions.Requests.Where(r => r.Instructions.Contains(marker)).ToList();
        int FullCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains(ReviewDeckBuilder.RequestMarker)
            && !r.Instructions.Contains(ReviewDeckIncremental.IncrementalRequestMarker) && !r.Instructions.Contains(ReviewDeckIncremental.MergeRequestMarker));
        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(
            request.Instructions.Contains(ReviewDeckIncremental.MergeRequestMarker)
                ? new CompletionResult(DeckMergeAnswer, new DecisionUsage(200, 50), 0.0002m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                : request.Instructions.Contains(ReviewDeckIncremental.IncrementalRequestMarker)
                    ? new CompletionResult(DeckUpdateAnswer, new DecisionUsage(500, 120), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                    : request.Instructions.Contains(ReviewDeckBuilder.RequestMarker)
                        ? new CompletionResult(DeckAnswer, new DecisionUsage(900, 300), 0.002m, "actual", new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                        : null);
        const string second = "d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2d2";
        const string third = "d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3";
        const string fourth = "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4";
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var original = policy.Deck;
        var diffFailure = factory.Host.DiffFailure;
        try
        {
            // GitHub #218 (reopened): these are whole-deck updates; outline-first decks are covered in DeckLazy.
            policy.Deck = new ReviewDeckPolicySettings { PerSlide = false };
            var pr = factory.Host.Open(21851, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            pr.Heads[second] = (DeckFilesAtSecondHead, DeckDiffAtSecondHead);
            pr.Ranges[(HeadSha, second)] = ([new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 0), new("src/Retry.cs", CodeHostFileStatus.Added, 4, 0)], DeckInterdiff);
            var id = await WalkPublishAsync(21851, PublishGraph(new Dictionary<string, object?>()),
            [
                Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([candidate], [], [])),
                Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput([candidate.Cid], [], true)),
            ]);
            using var client = factory.CreateClient();
            async Task MoveHeadAsync(string sha)
            {
                // The run's head follows the PR's (GitHub #259: the PR's own diff is always its current head's).
                lock (pr)
                    pr.HeadSha = sha;
                await using var scope = factory.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewIterations.Where(i => i.RunId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.HeadSha, sha));
            }

            // The first head: a deck from scratch (no previous deck), one call.
            var (full, updates) = (FullCalls(), Requests(ReviewDeckIncremental.IncrementalRequestMarker).Count);
            var first = (await OpenAsync(client, id, null)).GetProperty("deck");
            first.GetProperty("updateMode").ValueKind.ShouldBe(JsonValueKind.Null);
            FullCalls().ShouldBe(full + 1);
            var firstId = first.GetProperty("id").GetString()!;
            var firstDetail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{firstId}");
            var firstSlides = firstDetail.GetProperty("story").GetProperty("slides").EnumerateArray().Select(s => s.GetRawText()).ToList();

            // The second head: one update call with the pack, the interdiff and the previous deck.
            await MoveHeadAsync(second);
            var opened = await OpenAsync(client, id, null);
            opened.GetProperty("cached").GetBoolean().ShouldBeFalse();
            FullCalls().ShouldBe(full + 1, "an update is not a deck from scratch");
            var update = Requests(ReviewDeckIncremental.IncrementalRequestMarker).Skip(updates).ShouldHaveSingleItem();
            var inputs = update.Inputs.ToDictionary(i => i.Name, i => i.Body);
            inputs.Keys.ShouldContain("deck.pr", "the latest pack");
            inputs["deck.diff"].ShouldContain("Retry.OnceAsync", customMessage: "the pack's diff is the new head's");
            inputs["deck.interdiff"].ShouldContain("+        await Retry.OnceAsync(ct);");
            inputs["deck.interdiff"].ShouldNotContain("Save_releases_the_lock", customMessage: "the interdiff leaves out files unchanged since the first head");
            inputs["deck.interdiff"].ShouldContain("(interdiff)");
            inputs["deck.previous"].ShouldContain("\"id\":\"flow1\"");
            inputs["deck.previous"].ShouldContain("Save without release", customMessage: "the previous deck's slides are sent");

            var deck = opened.GetProperty("deck");
            deck.GetProperty("updateMode").GetString().ShouldBe("incremental");
            deck.GetProperty("previousDeckId").GetString().ShouldBe(firstId);
            deck.GetProperty("previousHeadSha").GetString().ShouldBe(HeadSha);
            (deck.GetProperty("inputTokens").GetInt64(), deck.GetProperty("costUsd").GetDecimal()).ShouldBe((500L, 0.001m));
            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{deck.GetProperty("id").GetString()}");
            ReviewDeckSchema.Validate(detail.GetProperty("story")).ShouldBeEmpty();
            var slides = detail.GetProperty("story").GetProperty("slides").EnumerateArray().Select(s => s.GetRawText()).ToList();
            var changes = detail.GetProperty("update").GetProperty("changes").EnumerateArray()
                .ToDictionary(c => c.GetProperty("id").GetString()!, c => c);
            detail.GetProperty("update").GetProperty("interdiff").GetString().ShouldBe("interdiff");
            detail.GetProperty("update").GetProperty("split").GetString().ShouldBe("single");
            detail.GetProperty("update").GetProperty("interdiffFiles").EnumerateArray().Select(f => f.GetString()).ShouldBe(["src/Lease.cs", "src/Retry.cs"]);

            // Unchanged slides are the previous deck's, byte for byte, and marked carried from the first head.
            foreach (var key in new[] { "questions", "rollout", "tests" })
            {
                var change = changes[key];
                change.GetProperty("status").GetString().ShouldBe("unchanged", key);
                change.GetProperty("carriedFrom").GetString().ShouldBe(HeadSha);
                var now = change.GetProperty("slide").GetInt32();
                firstSlides.ShouldContain(slides[now], $"{key} is carried over unchanged");
            }

            // The touched flow is updated with the model's note; the new file gets a new flow slide.
            changes["flow1"].GetProperty("status").GetString().ShouldBe("updated");
            changes["flow1"].GetProperty("note").GetString().ShouldBe("SaveAsync now retries once after the release");
            slides[changes["flow1"].GetProperty("slide").GetInt32()].ShouldContain("Retry once");
            changes["flow2"].GetProperty("status").GetString().ShouldBe("added");
            slides[changes["flow2"].GetProperty("slide").GetInt32()].ShouldContain("Retry path");
            changes["change"].GetProperty("status").GetString().ShouldBe("updated", "code recomputes the totals and the file list");
            slides.Count.ShouldBe(firstSlides.Count + 1);
            using (var old = await client.GetAsync($"/api/review-runs/{id}/decks/{firstId}"))
                old.StatusCode.ShouldBe(HttpStatusCode.OK, "the previous deck stays readable");

            // A force push: the second head is not reachable, so the whole diff is the interdiff, and the update says so.
            pr.Heads[third] = (DeckFilesAtSecondHead, DeckDiffAtSecondHead);
            factory.Host.DiffFailure = range => range.SinceSha == second
                ? new CodeHostException(CodeHostFailureKind.NotFound, "No common ancestor")
                : diffFailure?.Invoke(range);
            await MoveHeadAsync(third);
            var forced = (await OpenAsync(client, id, null)).GetProperty("deck");
            forced.GetProperty("previousHeadSha").GetString().ShouldBe(second);
            var forcedRequest = Requests(ReviewDeckIncremental.IncrementalRequestMarker).Last();
            var forcedInterdiff = forcedRequest.Inputs.Single(i => i.Name == "deck.interdiff").Body;
            forcedInterdiff.ShouldContain("(full-diff)");
            forcedInterdiff.ShouldContain("not reachable");
            forcedInterdiff.ShouldContain("Save_releases_the_lock", customMessage: "the whole diff base..head is sent");
            var forcedUpdate = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{forced.GetProperty("id").GetString()}")).GetProperty("update");
            forcedUpdate.GetProperty("interdiff").GetString().ShouldBe("full-diff");
            forcedUpdate.GetProperty("interdiffNote").GetString()!.ShouldContain("whole diff");
            factory.Host.DiffFailure = diffFailure;

            // Over the budget: one call per touched slide group (and one for the new file), then a merge call; each call's usage is recorded.
            policy.Deck = new ReviewDeckPolicySettings { BudgetChars = 600, PerSlide = false };
            pr.Heads[fourth] = ([.. DeckFilesAtSecondHead, new("src/Backoff.cs", CodeHostFileStatus.Added, 3, 0)], DeckDiffAtSecondHead + "\n" + BackoffSection);
            pr.Ranges[(third, fourth)] = ([new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 0), new("src/Backoff.cs", CodeHostFileStatus.Added, 3, 0)],
                DeckInterdiff.Split("diff --git a/src/Retry.cs")[0] + BackoffSection);
            await MoveHeadAsync(fourth);
            var (before, merges) = (Requests(ReviewDeckIncremental.IncrementalRequestMarker).Count, Requests(ReviewDeckIncremental.MergeRequestMarker).Count);
            var split = (await OpenAsync(client, id, null)).GetProperty("deck");
            var groupCalls = Requests(ReviewDeckIncremental.IncrementalRequestMarker).Count - before;
            groupCalls.ShouldBeGreaterThan(1, "an oversized update is split into several calls");
            Requests(ReviewDeckIncremental.MergeRequestMarker).Count.ShouldBe(merges + 1);
            Requests(ReviewDeckIncremental.IncrementalRequestMarker).Skip(before)
                .ShouldContain(r => r.Inputs.Any(i => i.Name == "deck.interdiff/src/Backoff.cs"), "the new file's interdiff is its own named input");
            Requests(ReviewDeckIncremental.IncrementalRequestMarker).Skip(before)
                .ShouldAllBe(r => r.Inputs.All(i => i.Name != "deck.diff"), "a split call does not resend the whole diff");
            var splitUpdate = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{split.GetProperty("id").GetString()}")).GetProperty("update");
            splitUpdate.GetProperty("split").GetString().ShouldBe("multi-call");
            splitUpdate.GetProperty("budgetChars").GetInt32().ShouldBe(600);
            var calls = splitUpdate.GetProperty("calls").EnumerateArray().ToList();
            calls.Count.ShouldBe(groupCalls + 1);
            calls.Last().GetProperty("name").GetString().ShouldBe("merge");
            split.GetProperty("inputTokens").GetInt64().ShouldBe(calls.Sum(c => c.GetProperty("inputTokens").GetInt64()));
            split.GetProperty("costUsd").GetDecimal().ShouldBe(groupCalls * 0.001m + 0.0002m);
            splitUpdate.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "change")
                .GetProperty("note").GetString().ShouldBe("a backoff type joins the retry");

            // Rebuild from scratch: one whole-deck call that ignores the previous deck.
            var (fullBefore, updatesBefore) = (FullCalls(), Requests(ReviewDeckIncremental.IncrementalRequestMarker).Count);
            using (var rebuilt = await client.PostAsJsonAsync($"/api/review-runs/{id}/decks", new { focus = (string?)null, rebuild = true }))
            {
                rebuilt.StatusCode.ShouldBe(HttpStatusCode.Created, await rebuilt.Content.ReadAsStringAsync());
                var row = await rebuilt.Content.ReadFromJsonAsync<JsonElement>();
                row.GetProperty("updateMode").GetString().ShouldBe("rebuild");
                row.GetProperty("previousDeckId").ValueKind.ShouldBe(JsonValueKind.Null);
                var rebuiltDetail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{row.GetProperty("id").GetString()}");
                rebuiltDetail.GetProperty("update").GetProperty("mode").GetString().ShouldBe("rebuild");
                rebuiltDetail.GetProperty("update").GetProperty("changes").GetArrayLength().ShouldBe(0);
            }
            (FullCalls(), Requests(ReviewDeckIncremental.IncrementalRequestMarker).Count).ShouldBe((fullBefore + 1, updatesBefore));
            factory.Completions.Requests.Last(r => r.Instructions.Contains(ReviewDeckBuilder.RequestMarker)).Inputs
                .ShouldNotContain(i => i.Name == "deck.previous", "a rebuild does not send the previous deck");

            // deck.incremental: false writes a new deck from scratch even with a previous one.
            policy.Deck = new ReviewDeckPolicySettings { Incremental = false, PerSlide = false };
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks")).GetProperty("incremental").GetBoolean().ShouldBeFalse();
            using (var plain = await client.PostAsJsonAsync($"/api/review-runs/{id}/decks", new { focus = (string?)null }))
            {
                plain.StatusCode.ShouldBe(HttpStatusCode.Created);
                (await plain.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updateMode").ValueKind.ShouldBe(JsonValueKind.Null);
            }
            (FullCalls(), Requests(ReviewDeckIncremental.IncrementalRequestMarker).Count).ShouldBe((fullBefore + 2, updatesBefore));
        }
        finally
        {
            policy.Deck = original;
            factory.Host.DiffFailure = diffFailure;
            factory.Completions.Prompted = null;
        }
    }
}
