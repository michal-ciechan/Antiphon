using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #218: after AddReviewDeckLazyGeneration each ReviewDecks row carries its cache key's prompt version, the generation call's tokens,
/// the regenerations' cost and the slide versions (default <c>[]</c>), and ReviewUserPreferences holds each viewer's deck preference. A deck
/// is found under its cache key (repo, PR, head SHA, kind, prompt version) and not under another head or prompt version; a regenerated slide
/// round-trips; a preference is written, replaced and read back.
/// </summary>
[Category("Integration")]
public sealed class ReviewDeckLazyGenerationSchemaTests
{
    [Test]
    public async Task Migrated_deck_cache_columns_and_user_preferences_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(m => m.EndsWith("_AddReviewDeckLazyGeneration", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('ReviewDecks', 'ReviewUserPreferences')
            """).ToListAsync();
        columns.ShouldContain("ReviewDecks.PromptVersion:character varying:NO");
        columns.ShouldContain("ReviewDecks.InputTokens:bigint:NO");
        columns.ShouldContain("ReviewDecks.OutputTokens:bigint:NO");
        columns.ShouldContain("ReviewDecks.RegenerationCostUsd:numeric:NO");
        columns.ShouldContain("ReviewDecks.SlideVersionsJson:text:NO");
        columns.ShouldContain("ReviewUserPreferences.Login:character varying:NO");
        columns.ShouldContain("ReviewUserPreferences.DeckGeneration:character varying:YES");
        columns.ShouldContain("ReviewUserPreferences.UpdatedAt:timestamp with time zone:NO");

        var now = new DateTime(2026, 12, 9, 13, 0, 0, DateTimeKind.Utc);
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
        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = run.Id, Repo = "acme/widgets", PrNumber = 7, HeadSha = new string('b', 40), BaseSha = new string('a', 40),
            Iteration = 1, Kind = "reviewer", Title = "acme/widgets#7 at bbbbbbb", Source = "lazy", Slides = 6, StoryJson = """{"version":1}""",
            HunksJson = """{"version":1}""", Model = "m", CostUsd = 0.002m, CreatedAt = now, PromptVersion = "v1-abc", InputTokens = 900, OutputTokens = 300,
        };
        await store.AddAsync(deck, default);

        var cached = (await store.FindCachedAsync(run.Id, "acme/widgets", 7, deck.HeadSha, "reviewer", "v1-abc", default)).ShouldHaveSingleItem();
        (cached.PromptVersion, cached.InputTokens, cached.OutputTokens, cached.RegenerationCostUsd).ShouldBe(("v1-abc", 900L, 300L, 0m));
        (await store.FindCachedAsync(run.Id, "acme/widgets", 7, new string('c', 40), "reviewer", "v1-abc", default)).ShouldBeEmpty("another head");
        (await store.FindCachedAsync(run.Id, "acme/widgets", 7, deck.HeadSha, "reviewer", "v1-new", default)).ShouldBeEmpty("another prompt version");
        (await db.ReviewDecks.AsNoTracking().SingleAsync(d => d.Id == deck.Id)).SlideVersionsJson.ShouldBe("[]");

        await store.UpdateSlidesAsync(deck.Id, """{"version":1,"slides":[]}""", """[{"slide":0,"version":2}]""", 0.0005m, default);
        db.ChangeTracker.Clear();
        var updated = (await store.FindAsync(deck.Id, default)).ShouldNotBeNull();
        (updated.StoryJson, updated.SlideVersionsJson, updated.RegenerationCostUsd)
            .ShouldBe(("""{"version":1,"slides":[]}""", """[{"slide":0,"version":2}]""", 0.0005m));
        (await store.RecentCostAsync("acme/widgets", default)).ShouldBe(0.002m);

        var preferences = new ReviewUserPreferenceStore(db);
        (await preferences.FindAsync("pat", default)).ShouldBeNull();
        await preferences.SetDeckGenerationAsync("pat", "never", now, default);
        await preferences.SetDeckGenerationAsync("pat", "lazy", now.AddMinutes(1), default);
        db.ChangeTracker.Clear();
        var row = (await preferences.FindAsync("pat", default)).ShouldNotBeNull();
        (row.DeckGeneration, row.UpdatedAt).ShouldBe(("lazy", now.AddMinutes(1)));
    }
}
