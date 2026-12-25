using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RoutingAndAcceptanceStoreTests
{
    [Test]
    public async Task Routing_owner_read_locks_the_row_until_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var owner = new Agent { Id = Guid.NewGuid(), Name = "routing owner" };
        db.Agents.Add(owner);
        await db.SaveChangesAsync();

        var store = new StandingSpecialistRoutingStore(db);
        await using var tx = await new EfUnitOfWork(db).BeginAsync(default, joinExisting: false);
        (await store.ReadOwnerAsync(owner.Id, locked: true, default)).ShouldNotBeNull().Id.ShouldBe(owner.Id);
        var route = new StandingSpecialistRouting { Id = Guid.NewGuid(), AgentId = owner.Id, CandidatesJson = "[]" };
        store.Add(route);
        await db.SaveChangesAsync();
        store.Detach(route);

        await using var observer = new AppDbContext(options);
        var observed = new StandingSpecialistRoutingStore(observer);
        (await observed.ReadRoutingAsync(owner.Id, default)).ShouldBeNull();
        await using (var contender = await observer.Database.BeginTransactionAsync())
        {
            await observer.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '250ms'");
            var error = await Should.ThrowAsync<Exception>(() => observed.ReadOwnerAsync(owner.Id, locked: true, default));
            error.GetBaseException().ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            await contender.RollbackAsync();
        }

        await tx.CommitAsync(default);
        (await observed.ReadRoutingAsync(owner.Id, default)).ShouldNotBeNull().Id.ShouldBe(route.Id);
    }

    [Test]
    public async Task Acceptance_store_observes_latest_committed_revision_with_board_coordinates()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var store = new CardCompletionAcceptanceStore(db);
        var card = (await store.ReadCardAsync(cardId, includeBoard: true, default)).ShouldNotBeNull();
        card.Board.Id.ShouldBe(boardId);
        var unit = new EfUnitOfWork(db);
        await using var tx = await unit.BeginAsync(default, joinExisting: false);
        var now = DateTime.UtcNow;
        var second = new CardCompletionAcceptance
        {
            Id = Guid.NewGuid(), CardId = card.Id, BoardId = boardId, ProjectId = card.Board.ProjectId,
            Revision = 2, ExpectedCardToken = card.ConcurrencyToken, Actor = "operator", RecordedAt = now,
        };
        store.Add(second);
        store.Add(new CardCompletionAcceptance
        {
            Id = Guid.NewGuid(), CardId = card.Id, BoardId = boardId, ProjectId = card.Board.ProjectId,
            Revision = 1, ExpectedCardToken = card.ConcurrencyToken, Actor = "operator", RecordedAt = now.AddSeconds(1),
        });
        await unit.SaveAsync(default);

        await using var observer = new AppDbContext(options);
        var observed = new CardCompletionAcceptanceStore(observer);
        (await observed.ReadLatestAsync(cardId, default)).ShouldBeNull();
        await tx.CommitAsync(default);
        (await observed.ReadLatestAsync(cardId, default)).ShouldNotBeNull().Id.ShouldBe(second.Id);
    }
}
