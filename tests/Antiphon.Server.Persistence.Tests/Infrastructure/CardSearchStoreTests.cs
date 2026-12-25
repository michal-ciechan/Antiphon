using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// Board search by GitHub issue number (owner request 2026-12-08): the real
/// <c>/api/cards/search</c> SQL — the ExternalIssueRefs EXISTS arm, the exact-reference forms and
/// the relevance-ranked keyset page — run against Postgres, where ILIKE/array/escape mistakes show.
/// </summary>
[Category("Integration")]
public sealed class CardSearchStoreTests
{
    private const string IssueUrl = "https://github.com/michal-ciechan/Antiphon/issues/183";

    [Test]
    public async Task Issue_numbers_identifiers_and_text_match_exactly_and_rank_reference_then_title_then_rest()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var project = new Project { Id = Guid.NewGuid(), Name = "Card search" };
        var board = new Board { Id = Guid.NewGuid(), Name = "Board", ProjectId = project.Id };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Backlog", StateKey = "backlog" };
        db.AddRange(project, board, column);

        var synced = Card("CARD-2339", "Board search", seconds: 1);
        var nearMiss = Card("CARD-1834", "Other", seconds: 2);
        var card183 = Card("CARD-0183", "Plain card", seconds: 3);
        var foreign = Card("ANT-183", "Foreign tracker", seconds: 4);
        var titled = Card("CARD-0500", "Fix the 183 regression", seconds: 5);
        var described = Card("CARD-0600", "Neutral", seconds: 6, description: "mentions 183 in the body");
        db.Cards.AddRange(synced, nearMiss, card183, foreign, titled, described);
        db.ExternalIssueRefs.AddRange(
            Issue(synced, "#183", IssueUrl, "octo-owner"),
            Issue(nearMiss, "#1830", "https://github.com/michal-ciechan/Antiphon/issues/1830", "someone"));
        await db.SaveChangesAsync();

        var store = new CardStore(db);

        // Bare number: exact identifier / issue / foreign-suffix first (newest first), then the
        // title hit, then the description hit; #1830 / CARD-1834 never match as substrings.
        (await SearchAsync(store, "183")).ShouldBe(new[]
        {
            (foreign.Id, 0), (card183.Id, 0), (synced.Id, 0), (titled.Id, 1), (described.Id, 2),
        });
        (await SearchAsync(store, "#183")).Select(hit => hit.Id).ShouldBe(new[] { foreign.Id, card183.Id, synced.Id });

        foreach (var issueOnly in new[] { "GH-183", "gh #183", "issue 183", "Issue #183", IssueUrl,
                     IssueUrl + "/", IssueUrl + "#issuecomment-1" })
            Describe(await SearchAsync(store, issueOnly)).ShouldBe(Describe([(synced.Id, 0)]), issueOnly);

        foreach (var identifier in new[] { "2339", "CARD-2339", "card 2339" })
            Describe(await SearchAsync(store, identifier)).ShouldBe(Describe([(synced.Id, 0)]), identifier);
        (await SearchAsync(store, "CARD-0183")).ShouldBe(new[] { (card183.Id, 0) });
        (await SearchAsync(store, "#1830")).ShouldBe(new[] { (nearMiss.Id, 0) });

        // Plain text reaches the issue author, key and URL as substrings.
        (await SearchAsync(store, "OCTO-own")).ShouldBe(new[] { (synced.Id, 2) });
        (await SearchAsync(store, "antiphon/issues/18")).Select(hit => hit.Id)
            .ShouldBe(new[] { nearMiss.Id, synced.Id });

        // The ranked keyset cursor walks every rank boundary one row at a time.
        var walked = new List<(Guid Id, int Rank)>();
        CardPageCursor? cursor = null;
        var filter = new CardReadFilter("183", false, null, null, board.Id);
        for (var page = 0; page < 10; page++)
        {
            var rows = await store.ReadPageAsync(filter, cursor, 1, default);
            if (rows.Count == 0) break;
            walked.Add((rows[0].Id, rows[0].Rank));
            cursor = new CardPageCursor(rows[0].Id, rows[0].Card.UpdatedAt, rows[0].Rank);
        }
        walked.ShouldBe(await SearchAsync(store, "183"));

        // The stamp stream (total + fingerprint) sees the same membership as the page.
        var stamps = new List<Guid>();
        await foreach (var stamp in store.StreamStamps(filter))
            stamps.Add(stamp.Id);
        stamps.Order().ShouldBe(walked.Select(hit => hit.Id).Order());

        static string Describe(IEnumerable<(Guid Id, int Rank)> hits) =>
            string.Join(' ', hits.Select(hit => $"{hit.Id}:{hit.Rank}"));

        async Task<List<(Guid Id, int Rank)>> SearchAsync(CardStore cards, string query) =>
            (await cards.ReadPageAsync(new CardReadFilter(query.Trim(), false, null, null, board.Id), null, 50, default))
                .Select(row => (row.Id, row.Rank)).ToList();

        Card Card(string identifier, string title, int seconds, string description = "") => new()
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = identifier,
            Title = title, Description = description, Status = CardStatus.Backlog,
            UpdatedAt = DateTime.UnixEpoch.AddSeconds(seconds),
        };
    }

    private static ExternalIssueRef Issue(Card card, string key, string url, string author) => new()
    {
        Id = Guid.NewGuid(), CardId = card.Id, TrackerKind = TrackerKind.GitHubIssues,
        ExternalId = Guid.NewGuid().ToString("N"), ExternalKey = key, Url = url, Author = author,
        LastSyncedAt = DateTime.UnixEpoch,
    };
}
