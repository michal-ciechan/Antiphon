using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #217: after AddReviewDecks the ReviewDecks table holds PR explainer decks (run artifacts keyed by repo, PR and head SHA)
/// with its repo/PR/head and run indexes and a cascade from ReviewRuns. A deck round-trips through the store: found by id, listed
/// for its run and for another run of the same PR, and deleted with its run.
/// </summary>
[Category("Integration")]
public sealed class ReviewDecksSchemaTests
{
    [Test]
    public async Task Migrated_review_decks_round_trip_and_cascade_with_the_run()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261209120406_AddReviewDecks");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewDecks'
            """).ToListAsync();
        columns.ShouldContain("Repo:character varying:NO");
        columns.ShouldContain("PrNumber:integer:YES");
        columns.ShouldContain("HeadSha:character varying:NO");
        columns.ShouldContain("StoryJson:text:NO");
        columns.ShouldContain("HunksJson:text:NO");
        columns.ShouldContain("ExecutionId:uuid:YES");
        columns.ShouldContain("CostUsd:numeric:NO");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewDecks'
            """).ToListAsync();
        indexes.ShouldContain("IX_ReviewDecks_Repo_PrNumber_HeadSha");
        indexes.ShouldContain("IX_ReviewDecks_RunId");

        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var first = Run(now, 7);
        var second = Run(now, 7);
        db.ReviewRuns.AddRange(first, second);
        await db.SaveChangesAsync();

        var store = new ReviewDeckStore(db);
        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = first.Id, Repo = "acme/widgets", PrNumber = 7, HeadSha = new string('b', 40), BaseSha = new string('a', 40),
            Iteration = 1, Kind = "reviewer", Title = "acme/widgets#7 at bbbbbbb", FocusFile = "src/Lease.cs", Source = "node", Slides = 6,
            StoryJson = """{"version":1}""", HunksJson = """{"version":1}""", ProblemsJson = "[]", Model = "m", CostUsd = 0.0021m, CreatedAt = now,
        };
        await store.AddAsync(deck, default);

        var found = (await store.FindAsync(deck.Id, default)).ShouldNotBeNull();
        (found.Repo, found.PrNumber, found.HeadSha, found.StoryJson, found.CostUsd).ShouldBe(("acme/widgets", (int?)7, deck.HeadSha, """{"version":1}""", 0.0021m));
        (await store.ListAsync(second.Id, "acme/widgets", 7, default)).ShouldHaveSingleItem().Id.ShouldBe(deck.Id, "a deck of another run of the same PR");
        (await store.ListAsync(second.Id, "acme/widgets", 8, default)).ShouldBeEmpty();

        db.ReviewRuns.Remove(first);
        await db.SaveChangesAsync();
        (await db.ReviewDecks.CountAsync()).ShouldBe(0, "a deck is deleted with its run");
    }

    private static ReviewRun Run(DateTime now, int number)
    {
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = number, Title = "t", AuthorLogin = "dana",
            OpenedByLogin = "dana", BaseRef = "main", HeadRef = "fix", BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = now,
        };
        return new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Publish, WorkflowName = "pr-review",
            WorkflowHash = "h", StartedAt = now, UpdatedAt = now,
        };
    }
}
