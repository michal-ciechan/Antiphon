using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string DeckDiff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,4 +10,6 @@ public sealed class Lease
             public async Task SaveAsync(CancellationToken ct)
             {
        -        await _db.SaveChangesAsync(ct);
        +        try { await _db.SaveChangesAsync(ct); }
        +        finally { _lock.Release(); }
        +        _released = true;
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
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> DeckFiles =
    [
        new("src/Lease.cs", CodeHostFileStatus.Modified, 3, 1),
        new("tests/LeaseTests.cs", CodeHostFileStatus.Added, 4, 0),
    ];

    private const string DeckAnswer = """
        {"summary":{"headline":"Release the lease after the save","why":"The lock leaked when the save threw","whyLabel":"documented",
          "points":[{"text":"The release moves into a finally","label":"inferred"}],"risk":{"level":"low","reason":"one method"}},
         "flows":[{"title":"Save path","nodes":[
            {"id":"save","label":"Lease.SaveAsync","state":"changed","symbol":"SaveAsync","hunks":["h1"],"path":"src/Lease.cs","line":12},
            {"id":"release","label":"Release the lock","state":"added","symbol":"_lock.Release","hunks":["h1"],"path":"src/Lease.cs","line":13},
            {"id":"old","label":"Save without release","state":"removed","hunks":["h1"]}],
           "edges":[{"from":"save","to":"release","state":"added"},{"from":"save","to":"old","state":"removed"}]}],
         "asks":[{"id":"q1","ask":"Can the release run before the flush completes?"}],
         "questions":[{"level":"minor","body":"Is the field still needed?","ask":"Who reads the lease's fields?","label":"inferred",
            "refs":[{"path":"src/Lease.cs","line":3}]}],
         "rollout":[{"text":"No flag; the change is internal","label":"inferred"}],
         "contracts":[]}
        """;

    /// <summary>
    /// GitHub #217: a graph with the deck node after verify writes a deck whose story validates against the published schema and whose
    /// hunks match the diff at the head SHA; every file:line resolves to a diff line or the file at head; the test plan has an in-PR
    /// unit row, a documented manual row and missing layers; the deck lists on the run, opens by its own route, downloads as one HTML
    /// file, and a second deck can be generated on demand with a focus anchor. A graph without the node makes no deck model calls.
    /// </summary>
    [Test]
    public async Task C217_Deck_node_after_verify_stores_a_schema_valid_deck_listed_opened_downloaded_and_generated_on_demand()
    {
        var withDeck = DeckGraph();
        var withoutDeck = PublishGraph(new Dictionary<string, object?>());
        var candidate = PublishCandidate("A", "The lock is released before the flush", 13) with { Check = "SEED-0004" };
        List<Antiphon.Server.Domain.Entities.ReviewNodeExecution> Rows() =>
        [
            Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput([candidate], [], [])),
            Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput([candidate.Cid], [], true)),
        ];
        int DeckCalls() => factory.Completions.Requests.Count(r => r.Instructions.Contains(ReviewDeckBuilder.RequestMarker));

        factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(
            request.Instructions.Contains(ReviewDeckBuilder.RequestMarker)
                ? new CompletionResult(DeckAnswer, new DecisionUsage(900, 300), 0.002m, "actual",
                    new DecisionServedBy(options.ProviderId, "Http", ScriptedCompletions.Model))
                : null);
        try
        {
            // Without the deck node: no deck model call and no deck.
            factory.Host.Open(21702, "No deck", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            var before = DeckCalls();
            var plain = await WalkPublishAsync(21702, withoutDeck, Rows());
            DeckCalls().ShouldBe(before, "a graph without the deck node makes no deck model calls");
            using var client = factory.CreateClient();
            var plainList = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{plain}/decks");
            plainList.GetProperty("decks").GetArrayLength().ShouldBe(0);
            plainList.GetProperty("deckNode").ValueKind.ShouldBe(JsonValueKind.Null);

            // With the deck node after verify.
            var pr = factory.Host.Open(21701, "Release the lease after the save", "dana", BaseSha, HeadSha, DeckFiles, DeckDiff);
            pr.Description = "Releases the lock in a finally.\n\nTested manually against staging.";
            pr.Signals = new([new("build", "completed", "success")], [new("lee", "APPROVED")]);
            var id = await WalkPublishAsync(21701, withDeck, Rows());
            DeckCalls().ShouldBe(before + 1);

            await using (var reader = factory.Services.CreateAsyncScope())
            {
                var db = reader.ServiceProvider.GetRequiredService<Antiphon.Server.Infrastructure.Data.AppDbContext>();
                var node = db.ReviewNodeExecutions.Single(n => n.RunId == id && n.NodeId == "deck");
                node.Status.ShouldBe(ReviewNodeStatus.Succeeded, node.Summary);
                db.ReviewNodeExecutions.Single(n => n.RunId == id && n.NodeId == "publish").Status.ShouldBe(ReviewNodeStatus.Succeeded);
            }

            var list = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks");
            list.GetProperty("deckNode").GetString().ShouldBe("deck");
            var summary = list.GetProperty("decks").EnumerateArray().ShouldHaveSingleItem();
            summary.GetProperty("source").GetString().ShouldBe("node");
            summary.GetProperty("headSha").GetString().ShouldBe(HeadSha);
            summary.GetProperty("currentRun").GetBoolean().ShouldBeTrue();
            var deckId = summary.GetProperty("id").GetString()!;
            summary.GetProperty("standalonePath").GetString().ShouldBe($"/reviews/{id:D}/decks/{deckId}");

            var deck = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks/{deckId}");
            var story = deck.GetProperty("story");
            ReviewDeckSchema.Validate(story).ShouldBeEmpty();
            story.GetProperty("pr").GetProperty("headSha").GetString().ShouldBe(HeadSha);
            story.GetProperty("pr").GetProperty("focusFile").GetString().ShouldBe("src/Lease.cs");
            story.GetProperty("pr").GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("label").GetString())
                .ShouldContain("1 checks passing");
            story.GetProperty("pr").GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("label").GetString())
                .ShouldContain("lee: approved");

            // The hunks match the diff at the head SHA.
            var hunks = JsonSerializer.Deserialize<DeckHunks>(deck.GetProperty("hunks").GetRawText(), ReviewWalk.Json)!;
            var lease = hunks.Hunks.First(h => h.Path == "src/Lease.cs");
            (lease.OldStart, lease.NewStart, lease.NewLines).ShouldBe((10, 10, 6));
            lease.Lines.Where(l => l.Kind == "add").Select(l => (l.New, l.Text.Trim()))
                .ShouldBe([((int?)12, "try { await _db.SaveChangesAsync(ct); }"), (13, "finally { _lock.Release(); }"), (14, "_released = true;")]);
            hunks.Hunks.Single(h => h.Path == "tests/LeaseTests.cs").Lines.Select(l => l.New).ShouldBe([1, 2, 3, 4]);

            // Every file:line resolves to a diff line at the head, or to a changed file at the head.
            var refs = Refs(story).ToList();
            refs.ShouldNotBeEmpty();
            foreach (var (path, line, inDiff) in refs)
            {
                hunks.Files.ShouldContain(f => f.Path == path);
                ReviewDeckHunksBuilder.InDiff(hunks, path, line).ShouldBe(inDiff, $"{path}:{line}");
            }
            refs.ShouldContain(("src/Lease.cs", 3, false));

            var rows = story.GetProperty("slides").EnumerateArray().SelectMany(s => s.GetProperty("columns").EnumerateArray().SelectMany(c => c.EnumerateArray()))
                .Single(b => b.GetProperty("type").GetString() == "tests").GetProperty("rows").EnumerateArray()
                .Select(r => (Layer: r.GetProperty("layer").GetString(), Status: r.GetProperty("status").GetString(), Name: r.GetProperty("name").GetString()))
                .ToList();
            rows.ShouldContain(("unit", "in-pr", "Save_releases_the_lock"));
            rows.Single(r => r.Layer == "manual").Status.ShouldBe("documented");
            rows.Single(r => r.Layer == "integration").Status.ShouldBe("missing");

            // The single-file download and the published schema.
            using var download = await client.GetAsync($"/api/review-runs/{id}/decks/{deckId}/download");
            download.StatusCode.ShouldBe(HttpStatusCode.OK);
            download.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
            download.Content.Headers.ContentDisposition!.FileName!.Trim('"').ShouldEndWith("-deck.html");
            var html = await download.Content.ReadAsStringAsync();
            html.ShouldNotContain("<script src", Case.Insensitive);
            html.ShouldContain("Save_releases_the_lock");
            var schema = await client.GetFromJsonAsync<JsonElement>("/api/review-decks/schema");
            schema.GetProperty("$defs").TryGetProperty("answer", out _).ShouldBeTrue();
            using var missing = await client.GetAsync($"/api/review-runs/{id}/decks/{Guid.NewGuid()}");
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);

            // On demand from the run page, focused by a diff anchor.
            var anchor = ReviewDeckHunksBuilder.Anchor("tests/LeaseTests.cs");
            using var generated = await client.PostAsJsonAsync($"/api/review-runs/{id}/decks", new { focus = $"#{anchor}R3" });
            generated.StatusCode.ShouldBe(HttpStatusCode.Created, await generated.Content.ReadAsStringAsync());
            var made = await generated.Content.ReadFromJsonAsync<JsonElement>();
            made.GetProperty("source").GetString().ShouldBe("on-demand");
            made.GetProperty("focusFile").GetString().ShouldBe("tests/LeaseTests.cs");
            DeckCalls().ShouldBe(before + 2);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/decks")).GetProperty("decks").GetArrayLength().ShouldBe(2);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{plain}/decks")).GetProperty("decks").GetArrayLength()
                .ShouldBe(0, "another PR's decks are not listed");
        }
        finally
        {
            factory.Completions.Prompted = null;
        }
    }

    /// <summary>The publish fixture graph with the deck node between verify and publish.</summary>
    private static WorkflowDefinition DeckGraph()
    {
        var graph = PublishGraph(new Dictionary<string, object?>());
        var deck = new WorkflowNode("deck", ReviewNodeKind.Completion, ReviewDeckSteps.Step, "Writes the PR explainer deck.",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["onFailure"] = "continue" });
        var edges = graph.Edges.Where(e => (e.From, e.To) != ("verify", "publish"))
            .Concat([new("verify", "deck", null, null, null, null), new("deck", "publish", null, null, null, null)]).ToList();
        return graph with { Nodes = [.. graph.Nodes, deck], Edges = edges };
    }

    /// <summary>Every <c>ref</c> and <c>refs</c> item in the story.</summary>
    private static IEnumerable<(string Path, int Line, bool InDiff)> Refs(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name == "ref" && property.Value.ValueKind == JsonValueKind.Object)
                    yield return Ref(property.Value);
                else if (property.Name == "refs" && property.Value.ValueKind == JsonValueKind.Array)
                    foreach (var item in property.Value.EnumerateArray())
                        yield return Ref(item);
                else
                    foreach (var nested in Refs(property.Value))
                        yield return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var nested in element.EnumerateArray().SelectMany(Refs))
                yield return nested;
        }

        static (string, int, bool) Ref(JsonElement r) =>
            (r.GetProperty("path").GetString()!, r.GetProperty("line").GetInt32(), r.GetProperty("inDiff").GetBoolean());
    }
}
