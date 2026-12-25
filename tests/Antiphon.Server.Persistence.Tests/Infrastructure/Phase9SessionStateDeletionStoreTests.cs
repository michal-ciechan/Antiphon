using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionStateDeletionStoreTests
{
    [Test]
    public async Task Board_membership_read_shares_the_delete_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var owner = new AppDbContext(options);
        await using var other = new AppDbContext(options);
        var now = DateTime.UnixEpoch.AddDays(1);
        var project = new Project { Id = Guid.NewGuid(), Name = "membership" };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "membership" };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Backlog" };
        var card = new Card { Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "CARD-1" };
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        session.CardId = card.Id;
        owner.AddRange(project, board, column, card, session);
        await owner.SaveChangesAsync();

        var store = new SessionStateDeletionStore(owner);
        (await store.SessionIdsAsync([board.Id], default)).ShouldBe(new[] { session.Id });
        (await store.SessionIdsAsync([Guid.NewGuid()], default)).ShouldBeEmpty();
        (await store.SessionIdsAsync([], default)).ShouldBeEmpty();
        await using var transaction = await new EfUnitOfWork(owner).BeginAsync(default, joinExisting: false);
        await owner.AgentSessions.Where(s => s.Id == session.Id).ExecuteDeleteAsync();
        (await store.SessionIdsAsync([board.Id], default)).ShouldBeEmpty();
        (await new SessionStateDeletionStore(other).SessionIdsAsync([board.Id], default)).ShouldBe(new[] { session.Id });
        await transaction.RollbackAsync(default);
        (await store.SessionIdsAsync([board.Id], default)).ShouldBe(new[] { session.Id });
    }
}
