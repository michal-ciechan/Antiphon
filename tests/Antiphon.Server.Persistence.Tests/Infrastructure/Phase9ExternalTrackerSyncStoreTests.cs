using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ExternalTrackerSyncStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Board_ref_card_and_queue_reads_track_and_include_as_the_sync_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (trackedId, linkedCardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3941");
        var (internalId, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3942");
        var tracked = db.Boards.Single(b => b.Id == trackedId);
        tracked.TrackerKind = TrackerKind.GitHubIssues;
        db.BoardWorkflowDefinitions.Add(new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(), BoardId = trackedId, Version = 1, Name = "Tracked", Content = "---\n---\n", IsActive = true,
            CreatedAt = At, UpdatedAt = At,
        });
        var staleCardId = await Phase9Rows.AddCardAsync(db, trackedId, "CARD-3943");
        var freeCardId = await Phase9Rows.AddCardAsync(db, trackedId, "CARD-3944");
        ExternalIssueRef Ref(Guid cardId, string externalId) => new()
        {
            Id = Guid.NewGuid(), CardId = cardId, TrackerKind = TrackerKind.GitHubIssues, ExternalId = externalId,
            ExternalKey = "#" + externalId, Url = "https://example.test/" + externalId, LastSyncedAt = At,
        };
        db.ExternalIssueRefs.AddRange(Ref(linkedCardId, "acme/app#1"), Ref(staleCardId, "acme/app#2"));
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "queue", Slug = "queue", WorkingDirectory = "/w", Details = "phase9", CreatedAt = At, UpdatedAt = At,
        };
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        foreach (var (cardId, position) in new[] { (freeCardId, 2), (staleCardId, 1), (linkedCardId, 3) })
        {
            var queued = db.Cards.Single(c => c.Id == cardId);
            queued.AssignedAgentId = agent.Id;
            queued.AgentQueuePosition = position;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ExternalTrackerSyncStore(db);

        var boards = await store.ListTrackerBoardsAsync(null, default);
        var board = boards.ShouldHaveSingleItem();
        board.Id.ShouldBe(trackedId);
        board.Project.ShouldNotBeNull();
        board.Columns.ShouldNotBeEmpty();
        board.WorkflowDefinitions.ShouldHaveSingleItem();
        db.Entry(board).State.ShouldBe(EntityState.Unchanged);
        (await store.ListTrackerBoardsAsync(internalId, default)).ShouldBeEmpty();
        (await store.ListTrackerBoardsAsync(trackedId, default)).ShouldHaveSingleItem().ShouldBeSameAs(board);

        var refs = await store.MapRefsAsync(TrackerKind.GitHubIssues, ["acme/app#1", "acme/app#9"], default);
        refs.Keys.ShouldBe(["acme/app#1"]);
        refs["acme/app#1"].Card.BoardColumn.ShouldNotBeNull();
        (await store.MapRefsAsync(TrackerKind.Linear, ["acme/app#1"], default)).ShouldBeEmpty();
        (await store.IsCardLinkedAsync(linkedCardId, default)).ShouldBeTrue();
        (await store.IsCardLinkedAsync(freeCardId, default)).ShouldBeFalse();
        (await store.FindBoardCardAsync(freeCardId, trackedId, default)).ShouldNotBeNull();
        (await store.FindBoardCardAsync(freeCardId, internalId, default)).ShouldBeNull();
        var stale = await store.ListStaleRefsAsync(TrackerKind.GitHubIssues, trackedId, ["acme/app#1"], default);
        stale.ShouldHaveSingleItem().ExternalId.ShouldBe("acme/app#2");
        stale[0].Card.BoardColumn.ShouldNotBeNull();
        (await store.ReadOtherQueuedCardsAsync(agent.Id, linkedCardId, default)).Select(c => c.Id).ShouldBe([staleCardId, freeCardId]);
        (await store.Identifiers.IdentifiersForBoardAsync(trackedId, default)).Order().ShouldBe(["CARD-3941", "CARD-3943", "CARD-3944"]);

        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = trackedId, BoardColumnId = board.Columns.First().Id, Identifier = "CARD-3945",
            Title = "new", Status = CardStatus.Backlog, CreatedAt = At, UpdatedAt = At,
        };
        store.AddCard(card);
        store.AddExternalIssueRef(Ref(card.Id, "acme/app#5"));
        await db.SaveChangesAsync();
        (await store.IsCardLinkedAsync(card.Id, default)).ShouldBeTrue();

        store.AddExternalIssueRef(Ref(freeCardId, "acme/app#5"));
        var failure = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        store.IsSaveFailure(failure).ShouldBeTrue();
        store.IsSaveFailure(new InvalidOperationException()).ShouldBeFalse();
        store.DescribeSaveFailure(failure).ShouldStartWith("duplicate value on IX_ExternalIssueRefs_");
        failure.InnerException.ShouldBeOfType<PostgresException>();
    }
}
