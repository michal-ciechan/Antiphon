using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardStoreTests
{
    [Test]
    public async Task Page_and_fingerprint_share_the_repeatable_read_snapshot()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var reader = new AppDbContext(options);
        await using var writer = new AppDbContext(options);
        var store = new CardStore(reader);
        var project = new Project { Id = Guid.NewGuid(), Name = "Card scope" };
        var board = new Board { Id = Guid.NewGuid(), Name = "Board", ProjectId = project.Id };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Backlog", StateKey = "backlog" };
        var before = NewCard("CARD-0001");
        var after = NewCard("CARD-0002");
        writer.AddRange(project, board, column, before);
        await writer.SaveChangesAsync();

        var filter = new CardReadFilter(null, false, null, CardStatus.Backlog, board.Id);
        var stamps = new List<CardStamp>();
        await using (var snapshot = await new EfUnitOfWork(reader).BeginAsync(default, IsolationLevel.RepeatableRead))
        {
            await foreach (var stamp in store.StreamStamps(filter))
                stamps.Add(stamp);
            stamps.ShouldHaveSingleItem().Id.ShouldBe(before.Id);

            writer.Cards.Add(after);
            await writer.SaveChangesAsync();

            (await store.ReadPageAsync(filter, null, 10, default)).ShouldHaveSingleItem().Id.ShouldBe(before.Id);
            await snapshot.CommitAsync(default);
        }
        (await store.ReadPageAsync(filter, null, 10, default)).Select(card => card.Id)
            .ShouldBe(new[] { after.Id, before.Id });

        Card NewCard(string identifier) => new()
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = identifier,
            Title = identifier, Status = CardStatus.Backlog,
            UpdatedAt = identifier == "CARD-0001" ? DateTime.UnixEpoch : DateTime.UnixEpoch.AddSeconds(1),
        };
    }
}
