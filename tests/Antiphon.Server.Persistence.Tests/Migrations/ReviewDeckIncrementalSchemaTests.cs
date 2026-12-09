using System.Text;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #218 follow-up: after AddReviewDeckIncrementalUpdate each ReviewDecks row records the deck it updated (PreviousDeckId,
/// PreviousHeadSha), the update mode and record (UpdateMode, UpdateJson) and whether it is stored in parts (StoredInParts), and
/// ReviewDeckParts holds a large deck's story, slides, hunks header and per-file hunks. A small deck stays in its columns; a large one is
/// stored in parts and read back whole (story and hunks byte-equivalent as JSON); a regenerated slide of a large deck replaces only the
/// story's parts; deleting the deck deletes its parts; the store finds the decks an update may start from (other heads only).
/// </summary>
[Category("Integration")]
public sealed class ReviewDeckIncrementalSchemaTests
{
    [Test]
    public async Task Migrated_incremental_columns_and_deck_parts_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(m => m.EndsWith("_AddReviewDeckIncrementalUpdate", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ReviewDecks', 'ReviewDeckParts')
            """).ToListAsync();
        columns.ShouldContain("ReviewDecks.PreviousDeckId:uuid:YES");
        columns.ShouldContain("ReviewDecks.PreviousHeadSha:character varying:YES");
        columns.ShouldContain("ReviewDecks.UpdateMode:character varying:YES");
        columns.ShouldContain("ReviewDecks.UpdateJson:text:YES");
        columns.ShouldContain("ReviewDecks.StoredInParts:boolean:NO");
        columns.ShouldContain("ReviewDeckParts.DeckId:uuid:NO");
        columns.ShouldContain("ReviewDeckParts.Name:character varying:NO");
        columns.ShouldContain("ReviewDeckParts.Ordinal:integer:NO");
        columns.ShouldContain("ReviewDeckParts.Content:text:NO");

        var now = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "t", AuthorLogin = "dana",
            OpenedByLogin = "dana", BaseRef = "main", HeadRef = "fix", BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = now,
        };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Publish, WorkflowName = "pr-review",
            WorkflowHash = "h", StartedAt = now, UpdatedAt = now,
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        var store = new ReviewDeckStore(db);

        // A small first deck stays in its columns.
        var small = Deck(run.Id, new string('b', 40), now, """{"version":1,"pr":{},"slides":[{"kicker":"The change"}]}""", """{"version":1,"hunks":[]}""");
        await store.AddAsync(small, default);
        (await db.ReviewDeckParts.CountAsync(p => p.DeckId == small.Id)).ShouldBe(0);

        // A large update is stored in parts and read back whole.
        var story = Story(40, 9_000);
        var hunks = Hunks(30, 4_000);
        var large = Deck(run.Id, new string('c', 40), now.AddMinutes(1), story, hunks);
        large.PreviousDeckId = small.Id;
        large.PreviousHeadSha = small.HeadSha;
        large.UpdateMode = "incremental";
        large.UpdateJson = """{"mode":"incremental","changes":[{"slide":0,"id":"change","status":"unchanged"}]}""";
        await store.AddAsync(large, default);
        large.StoryJson.ShouldBe(story, "the caller keeps the whole deck");
        db.ChangeTracker.Clear();

        var row = await db.ReviewDecks.AsNoTracking().SingleAsync(d => d.Id == large.Id);
        (row.StoredInParts, row.StoryJson, row.HunksJson).ShouldBe((true, "", ""));
        (row.PreviousDeckId, row.PreviousHeadSha, row.UpdateMode).ShouldBe((small.Id, small.HeadSha, "incremental"));
        row.UpdateJson.ShouldContain("\"unchanged\"");
        var names = await db.ReviewDeckParts.AsNoTracking().Where(p => p.DeckId == large.Id).OrderBy(p => p.Ordinal).Select(p => p.Name).ToListAsync();
        names.Count(n => n.StartsWith("slide/", StringComparison.Ordinal)).ShouldBe(40);
        names.Count(n => n.StartsWith("hunks/", StringComparison.Ordinal)).ShouldBe(30, "one part per file's hunks");
        names.ShouldContain("story");
        names.ShouldContain("hunks");

        var read = (await store.FindAsync(large.Id, default)).ShouldNotBeNull();
        Same(read.StoryJson, story).ShouldBeTrue("the story assembles from its parts");
        Same(read.HunksJson, hunks).ShouldBeTrue("the hunks assemble from their parts");
        (await store.FindAsync(small.Id, default)).ShouldNotBeNull().StoryJson.ShouldBe(small.StoryJson);

        // The decks an update may start from: other heads only.
        (await store.FindPreviousAsync(run.Id, "acme/widgets", 7, new string('c', 40), "reviewer", default)).Select(h => h.Id).ShouldBe([small.Id]);
        var previous = await store.FindPreviousAsync(run.Id, "acme/widgets", 7, new string('d', 40), "reviewer", default);
        previous.Select(h => h.Id).ShouldBe([large.Id, small.Id], "newest first");
        (previous[0].PreviousDeckId, previous[0].UpdateMode).ShouldBe((small.Id, "incremental"));

        // A regenerated slide of a large deck replaces the story's parts only.
        var regenerated = Story(41, 9_000);
        await store.UpdateSlidesAsync(large.Id, regenerated, "[]", 0.001m, default);
        db.ChangeTracker.Clear();
        var after = (await store.FindAsync(large.Id, default)).ShouldNotBeNull();
        Same(after.StoryJson, regenerated).ShouldBeTrue();
        Same(after.HunksJson, hunks).ShouldBeTrue();
        (await db.ReviewDeckParts.CountAsync(p => p.DeckId == large.Id && p.Name.StartsWith("slide/"))).ShouldBe(41);

        // Parts go with their deck.
        await db.ReviewDecks.Where(d => d.Id == large.Id).ExecuteDeleteAsync();
        (await db.ReviewDeckParts.CountAsync(p => p.DeckId == large.Id)).ShouldBe(0);
    }

    private static ReviewDeck Deck(Guid runId, string head, DateTime at, string story, string hunks) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, Repo = "acme/widgets", PrNumber = 7, HeadSha = head, BaseSha = new string('a', 40), Iteration = 1,
        Kind = "reviewer", Title = $"acme/widgets#7 at {head[..7]}", Source = "lazy", Slides = 1, StoryJson = story, HunksJson = hunks,
        Model = "m", CostUsd = 0.001m, CreatedAt = at, PromptVersion = "v1-abc",
    };

    private static string Story(int slides, int chars) => JsonSerializer.Serialize(new
    {
        version = 1,
        pr = new { repo = "acme/widgets", number = 7 },
        slides = Enumerable.Range(0, slides).Select(i => new { kicker = "Call path", title = $"Flow {i}", layout = "single", note = new string('x', chars) }),
    });

    private static string Hunks(int files, int chars) => JsonSerializer.Serialize(new
    {
        version = 1,
        headSha = new string('c', 40),
        files = Enumerable.Range(0, files).Select(i => new { path = $"src/F{i}.cs" }),
        hunks = Enumerable.Range(0, files * 2).Select(i => new { id = $"h{i + 1}", path = $"src/F{i / 2}.cs", text = new string('y', chars) }),
    });

    private static bool Same(string a, string b) =>
        JsonSerializer.Serialize(JsonDocument.Parse(a).RootElement) == JsonSerializer.Serialize(JsonDocument.Parse(b).RootElement)
        || Normalized(a) == Normalized(b);

    private static string Normalized(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var text = new StringBuilder();
        Write(doc.RootElement, text);
        return text.ToString();

        static void Write(JsonElement e, StringBuilder s)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    s.Append('{');
                    foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        s.Append(p.Name).Append(':');
                        Write(p.Value, s);
                        s.Append(',');
                    }

                    s.Append('}');
                    break;
                case JsonValueKind.Array:
                    s.Append('[');
                    foreach (var item in e.EnumerateArray())
                    {
                        Write(item, s);
                        s.Append(',');
                    }

                    s.Append(']');
                    break;
                default:
                    s.Append(e.GetRawText());
                    break;
            }
        }
    }
}
