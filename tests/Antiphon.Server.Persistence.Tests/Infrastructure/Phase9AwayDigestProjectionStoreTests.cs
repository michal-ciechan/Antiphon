using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AwayDigestProjectionStoreTests
{
    [Test]
    public async Task Roots_family_completed_cards_and_review_moves_read_untracked_within_the_window()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var since = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc);
        var until = since.AddHours(4);
        var root = Phase9Rows.Task(since.AddHours(1));
        var check = Phase9Rows.Task(since.AddHours(1), role: AgentTaskRole.Check);
        var child = Phase9Rows.Task(since.AddHours(1));
        child.RootTaskId = root.Id;
        child.ParentTaskId = root.Id;
        db.AgentTasks.AddRange(root, check, child);
        var (boardId, doneId) = await Phase9Rows.BoardWithCardAsync(db, "AWAY-1");
        var reviewId = await Phase9Rows.AddCardAsync(db, boardId, "AWAY-2");
        var lateId = await Phase9Rows.AddCardAsync(db, boardId, "AWAY-3");
        var done = await db.Cards.FindAsync(doneId);
        done!.CompletedAt = until;
        var late = await db.Cards.FindAsync(lateId);
        late!.CompletedAt = until.AddTicks(10);
        var review = await db.Cards.FindAsync(reviewId);
        review!.Status = CardStatus.Review;
        CardRevision Move(Guid cardId, CardStatus to, DateTime at) => new()
        {
            Id = Guid.NewGuid(), CardId = cardId, RevisionNumber = Random.Shared.Next(1000, 1_000_000), Kind = CardRevisionKind.Move,
            FromStatus = CardStatus.Backlog, ToStatus = to, CreatedAt = at,
        };
        db.CardRevisions.AddRange(
            Move(reviewId, CardStatus.Review, since.AddHours(2)),
            Move(reviewId, CardStatus.Review, since),
            Move(doneId, CardStatus.Done, since.AddHours(2)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AwayDigestProjectionStore(db);

        (await store.ListRootTasksAsync(default)).Select(t => t.Id).ShouldBe([root.Id]);
        (await store.ListFamilyAsync([root.Id], default)).Select(t => t.Id).ShouldBe([root.Id, child.Id], ignoreOrder: true);
        (await store.ListCompletedCardsAsync(since, until, default))
            .ShouldBe([new AwayDigestCardDto("AWAY-1", "AWAY-1", until, null, false)]);
        var moves = await store.ListReviewMovesAsync(since, until, default);
        moves.ShouldHaveSingleItem().Card.Identifier.ShouldBe("AWAY-2");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
