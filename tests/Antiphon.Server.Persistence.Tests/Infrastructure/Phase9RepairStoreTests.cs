using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RepairStoreTests
{
    [Test]
    public async Task Channel_preview_uses_creation_and_id_order_for_equal_acceptance_times()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc);
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "test", ExternalId = "preview",
            CreatedAt = now, UpdatedAt = now.AddMinutes(2)
        };
        ChannelOutboundDelivery Delivery(string id, DateTime created, ChannelOutboundDeliveryState state) => new()
        {
            Id = Guid.Parse(id), SourceKey = id, ChannelId = channel.Id, CreatedAt = created,
            DeadlineAt = now.AddMinutes(1), PublishedAt = now, State = state
        };
        var older = Delivery("00000000-0000-0000-0000-000000000001", now, ChannelOutboundDeliveryState.Published);
        var newest = Delivery("00000000-0000-0000-0000-000000000002", now, ChannelOutboundDeliveryState.Published);
        var pending = Delivery("00000000-0000-0000-0000-000000000003", now.AddSeconds(1), ChannelOutboundDeliveryState.Pending);
        db.AddRange(channel, older, newest, pending);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new ChannelOutboundMetadataStore(db);
        await store.UpdatePreviewAsync(await store.ReadAsync(older.Id, default), now, "old", default);
        (await db.ChatChannels.AsNoTracking().SingleAsync()).LastReplyAt.ShouldBeNull();

        await store.UpdatePreviewAsync(await store.ReadAsync(newest.Id, default), now, "new", default);
        var projected = await db.ChatChannels.AsNoTracking().SingleAsync();
        projected.LastReplyAt.ShouldBe(now);
        projected.LastReplyPreview.ShouldBe("new");
        projected.UpdatedAt.ShouldBe(channel.UpdatedAt);
    }

    [Test]
    public async Task Cleanup_reads_the_last_done_transition_and_excludes_other_cards_and_issued_endpoints()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var otherCardId = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0002");
        var now = DateTime.UtcNow;
        CardRevision Revision(int number, CardStatus from) => new()
        {
            Id = Guid.NewGuid(), CardId = cardId, Kind = CardRevisionKind.Move, RevisionNumber = number,
            FromStatus = from, ToStatus = CardStatus.Done, CreatedAt = now
        };
        var old = Revision(1, CardStatus.Review);
        var current = Revision(2, CardStatus.Review);
        var columnMove = Revision(3, CardStatus.Done);
        var owned = Phase9Rows.Task(now, cardId: cardId);
        db.AddRange(old, current, columnMove, owned, Phase9Rows.Task(now, cardId: otherCardId));
        await db.SaveChangesAsync();

        var store = new CardWorktreeCleanupStore(db);
        var cleanup = new CardWorktreeCleanup
        {
            Id = Guid.NewGuid(), CardId = cardId, DoneRevisionId = old.Id, DoneAt = now, CreatedAt = now
        };
        var target = new CardWorktreeCleanupTarget
        {
            Id = Guid.NewGuid(), CleanupId = cleanup.Id, TaskId = owned.Id, TaskAttempt = 1, CreatedAt = now
        };
        var endpoint = new CardWorktreeCleanupEndpoint
        {
            Id = Guid.NewGuid(), TargetId = target.Id, EndpointIdentity = "local", UpdatedAt = now
        };
        var revoked = new CardWorktreeCleanupEndpoint
        {
            Id = Guid.NewGuid(), TargetId = target.Id, EndpointIdentity = "other", UpdatedAt = now,
            State = CardWorktreeCleanupEndpointState.Revoked
        };
        var issued = new CardWorktreeCleanupEndpoint
        {
            Id = Guid.NewGuid(), TargetId = target.Id, EndpointIdentity = "issued", UpdatedAt = now,
            OperationId = Guid.NewGuid(), State = CardWorktreeCleanupEndpointState.IntentRecorded
        };
        store.Add(cleanup);
        store.Add(target);
        store.Add(endpoint);
        store.Add(revoked);
        store.Add(issued);
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.FindDoneRevisionAsync(cardId, default))!.Id.ShouldBe(current.Id);
        (await store.ReadCardTasksAsync(cardId, default)).ShouldHaveSingleItem().Id.ShouldBe(owned.Id);
        (await store.ReadCommittedTargetIdsAsync(cardId, old.Id, default)).ShouldBe([target.Id]);
        (await store.ReadCommittedTargetIdsAsync(otherCardId, old.Id, default)).ShouldBeEmpty();
        (await store.ReadRevocableEndpointsAsync(cardId, old.Id, default)).ShouldBeEmpty();
        (await store.ReadRevocableEndpointsAsync(cardId, current.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(endpoint.Id);
        (await store.ReadTargetWithEndpointsAsync(target.Id, default)).Endpoints.Count.ShouldBe(3);
    }
}
