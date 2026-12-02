using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ResponseAndCardFileStoreTests
{
    [Test]
    public async Task Card_file_store_counts_private_cards_without_projecting_them()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, visible) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9101");
        var hidden = await Phase9Rows.AddCardAsync(db, boardId, "CARD-9102");
        (await db.Cards.SingleAsync(c => c.Id == hidden)).CardFileVisibility = CardFileVisibility.Private;
        await db.SaveChangesAsync();

        var store = new CardTaskFileStore(db);
        (await store.CountCardsAsync(boardId, default)).ShouldBe(2);
        (await store.ListPublicCardsAsync(boardId, default)).Select(c => c.Id).ShouldBe([visible]);
        (await store.ListOwnershipAsync(default)).Single().Id.ShouldBe(boardId);
        (await store.FindCardAsync(hidden, default))!.CardFileVisibility.ShouldBe(CardFileVisibility.Private);
    }

    [Test]
    public async Task Response_store_records_one_answer_and_preserves_published_debt_state()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9103");
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var audit = new CardComment { Id = Guid.NewGuid(), CardId = cardId, Body = "Seed audit", Author = "test", CreatedAt = now };
        var published = Nudge(1, ExpectationOperatorOutboxState.Published);
        var due = Nudge(2, ExpectationOperatorOutboxState.Due);
        db.AddRange(audit, published, due);
        await db.SaveChangesAsync();

        var store = new ExpectationResponseStore(db);
        (await store.ReadRotatedPageAsync("response", published: true, now, 25, default)).Single().Id.ShouldBe(published.Id);
        (await store.ReadRotatedPageAsync("response", published: false, now, 25, default)).Single().Id.ShouldBe(due.Id);
        (await store.TryRecordAnswerAsync(published.Id, 12, now, default)).ShouldBe(1);
        (await store.TryRecordAnswerAsync(published.Id, 13, now, default)).ShouldBe(0);
        (await store.TryRecordAnswerAsync(due.Id, 14, now, default)).ShouldBe(1);
        (await store.ReadPublicationAsync(published.Id, default)).OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Published);
        (await store.ReadPublicationAsync(due.Id, default)).OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Suppressed);
        (await db.ExpectationNudges.AsNoTracking().SingleAsync(n => n.Id == published.Id)).AnsweredSequence.ShouldBe(12);

        ExpectationNudge Nudge(int ordinal, ExpectationOperatorOutboxState state) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = "response", Ordinal = ordinal, Body = "Inspect the queue",
            BodyDigest = new string('a', 64), AuditCommentId = audit.Id, CreatedAt = now, OperatorOutboxState = state,
        };
    }
}
