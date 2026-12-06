using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DecisionCardNotifierStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Digest_channels_are_untracked_and_decision_cards_are_tracked_and_filtered()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        ChatChannel Channel(bool digest) => new()
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "-" + Guid.NewGuid().ToString("N"),
            Kind = ChatChannelKind.Direct, Title = "c", Enabled = true, DigestEnabled = digest, CreatedAt = At, UpdatedAt = At,
        };
        var digest = Channel(true);
        db.ChatChannels.AddRange(digest, Channel(false));
        await db.SaveChangesAsync();
        var (boardId, waiting) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var decided = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0002");
        var unasked = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0003");
        foreach (var card in db.Cards.Where(c => c.Id == waiting || c.Id == unasked))
            card.Status = CardStatus.NeedsDecision;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DecisionCardNotifierStore(db);

        (await store.ListDigestChannelIdsAsync(default)).ShouldBe([digest.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
        var cards = await store.ListDecisionCardsAsync(new Dictionary<Guid, int> { [waiting] = 1, [decided] = 2 }.Keys, default);
        cards.ShouldHaveSingleItem().Id.ShouldBe(waiting);
        db.Entry(cards[0]).State.ShouldBe(EntityState.Unchanged);
    }
}
