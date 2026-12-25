using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #219: after AddReviewDeckKindsAndMembers, ReviewDeckMembers holds the pull requests of a deck over several (repo, PR, the run it
/// was read from, the pinned head SHA and the title, in order) with an index on (Repo, PrNumber). A linked-change deck over two repos
/// round-trips its members; the deck is listed on a member PR's run page (the store's listing by repo and PR includes it); the store finds
/// each PR's runs with their head now (the latest iteration's) and runs whose title or branch has a ticket key; deleting the deck deletes
/// its members.
/// </summary>
[Category("Integration")]
public sealed class ReviewDeckMembersSchemaTests
{
    [Test]
    public async Task Migrated_deck_members_round_trip_and_list_the_deck_on_every_member_pr()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(m => m.EndsWith("_AddReviewDeckKindsAndMembers", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewDeckMembers'
            """).ToListAsync();
        columns.ShouldBe(["DeckId:uuid:NO", "Ordinal:integer:NO", "Repo:character varying:NO", "PrNumber:integer:NO", "RunId:uuid:YES",
            "HeadSha:character varying:NO", "Title:character varying:NO"], ignoreOrder: true);
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewDeckMembers'
            """).ToListAsync();
        indexes.ShouldContain("IX_ReviewDeckMembers_Repo_PrNumber");

        var now = new DateTime(2026, 12, 9, 16, 0, 0, DateTimeKind.Utc);
        var api = Run("acme/api", 12, "CARD-77 Write the lease owner", "card-77-api", now);
        var web = Run("acme/web", 34, "Show the lease owner", "feature/CARD-77-web", now.AddMinutes(1));
        db.ReviewRuns.AddRange(api, web);
        db.ReviewIterations.Add(new ReviewIteration
        {
            Id = Guid.NewGuid(), RunId = web.Id, Iteration = 1, Round = 1, Trigger = "push", HeadSha = new string('e', 40), BaseSha = new string('a', 40),
            StartedAt = now,
        });
        await db.SaveChangesAsync();
        var store = new ReviewDeckStore(db);

        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = api.Id, Repo = "acme/api", PrNumber = 12, HeadSha = new string('b', 40), BaseSha = new string('a', 40),
            Iteration = 1, Kind = "linked", Title = "Linked change: acme/api#12, acme/web#34", Source = "on-demand", Slides = 3,
            StoryJson = """{"version":1,"pr":{},"slides":[]}""", HunksJson = """{"version":1,"hunks":[]}""", CreatedAt = now, PromptVersion = "v1-linked-x",
        };
        await store.AddAsync(deck, default);
        await store.AddMembersAsync(
        [
            new ReviewDeckMember { DeckId = deck.Id, Ordinal = 0, Repo = "acme/api", PrNumber = 12, RunId = api.Id, HeadSha = new string('b', 40), Title = api.Subject.Title },
            new ReviewDeckMember { DeckId = deck.Id, Ordinal = 1, Repo = "acme/web", PrNumber = 34, RunId = web.Id, HeadSha = new string('d', 40), Title = web.Subject.Title },
        ], default);
        db.ChangeTracker.Clear();

        var members = await store.ListMembersAsync([deck.Id], default);
        members.Select(m => (m.Ordinal, m.Repo, m.PrNumber, m.RunId, m.HeadSha)).ShouldBe(
            [(0, "acme/api", 12, (Guid?)api.Id, new string('b', 40)), (1, "acme/web", 34, (Guid?)web.Id, new string('d', 40))]);

        // The member PR's run page lists the deck (it was made from the other run).
        (await store.ListAsync(web.Id, "acme/web", 34, default)).Select(h => (h.Id, h.Kind)).ShouldContain((deck.Id, "linked"));
        (await store.ListAsync(Guid.NewGuid(), "acme/web", 99, default)).ShouldBeEmpty();

        // Each PR's runs with the head now: the latest iteration's, else the subject's.
        var runs = await store.FindPrRunsAsync([("acme/api", 12), ("acme/web", 34)], default);
        runs.Select(r => (r.Repo, r.PrNumber, r.HeadSha)).ShouldBe([("acme/web", 34, new string('e', 40)), ("acme/api", 12, new string('b', 40))],
            "newest first; acme/web#34 moved to its iteration's head");

        // Runs that share a ticket key, by title or branch.
        (await store.FindRunsMentioningAsync("CARD-77", 10, default)).Select(r => r.RunId).ShouldBe([web.Id, api.Id], ignoreOrder: true);
        (await store.FindRunsMentioningAsync("CARD-78", 10, default)).ShouldBeEmpty();

        // Members go with their deck.
        await db.ReviewDecks.Where(d => d.Id == deck.Id).ExecuteDeleteAsync();
        (await db.ReviewDeckMembers.CountAsync(m => m.DeckId == deck.Id)).ShouldBe(0);
    }

    private static ReviewRun Run(string repo, int pr, string title, string branch, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        Subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, PrNumber = pr, Title = title, AuthorLogin = "dana", OpenedByLogin = "dana",
            BaseRef = "main", HeadRef = branch, BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = at,
        },
        Status = ReviewRunStatus.Closed, Stage = ReviewStage.Publish, WorkflowName = "pr-review", WorkflowHash = "h", StartedAt = at, UpdatedAt = at,
    };
}
