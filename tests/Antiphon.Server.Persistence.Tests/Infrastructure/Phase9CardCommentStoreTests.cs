using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardCommentStoreTests
{
    [Test]
    public async Task Card_is_tracked_comments_are_untracked_in_creation_then_id_order_and_the_add_saves()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9211");
        var otherCard = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9212");
        db.ChangeTracker.Clear();
        var at = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        CardComment Comment(Guid card, Guid id, DateTime createdAt) => new()
        {
            Id = id, CardId = card, Body = "body", Origin = CardCommentOrigin.Antiphon, CreatedAt = createdAt,
        };
        var low = new Guid("00000000-0000-0000-0000-000000000001");
        var high = new Guid("00000000-0000-0000-0000-000000000002");
        var store = new CardCommentStore(db);
        var work = new EfUnitOfWork(db);
        store.AddComment(Comment(cardId, Guid.NewGuid(), at.AddMinutes(1)));
        store.AddComment(Comment(cardId, high, at));
        store.AddComment(Comment(cardId, low, at));
        store.AddComment(Comment(otherCard, Guid.NewGuid(), at));
        await work.SaveAsync(default);
        db.ChangeTracker.Clear();

        var card = (await store.FindCardAsync(cardId, default)).ShouldNotBeNull();
        db.Entry(card).State.ShouldBe(EntityState.Unchanged);
        (await store.FindCardAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Clear();
        var comments = await store.ListCommentsAsync(cardId, default);
        comments.Count.ShouldBe(3);
        comments.Take(2).Select(c => c.Id).ShouldBe([low, high]);
        comments[2].CreatedAt.ShouldBe(at.AddMinutes(1));
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
