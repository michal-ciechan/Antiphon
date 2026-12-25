using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9BoardStoreTests
{
    [Test]
    public async Task Saved_board_graph_and_column_order_are_visible_after_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        var store = new BoardStore(writer);
        var work = new EfUnitOfWork(writer);
        var now = DateTime.UtcNow;
        var project = new Project { Id = Guid.NewGuid(), Name = "board store", CreatedAt = now, UpdatedAt = now };
        writer.Projects.Add(project);
        await work.SaveAsync(default);
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Project = project, Name = "board",
            CreatedAt = now, UpdatedAt = now,
        };
        board.Columns.Add(new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "done", Name = "Done",
            ColumnOrder = 1, CardStatus = CardStatus.Done, CreatedAt = now, UpdatedAt = now,
        });
        board.Columns.Add(new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog",
            ColumnOrder = 0, CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
        });

        await using var reader = new AppDbContext(options);
        var reads = new BoardStore(reader);
        await using (var tx = await work.BeginAsync(default))
        {
            store.Add(board);
            await work.SaveAsync(default);
            (await reads.ExistsAsync(board.Id, default)).ShouldBeFalse();
            await tx.CommitAsync(default);
        }

        (await reads.NameExistsAsync(project.Id, board.Name, default)).ShouldBeTrue();
        var graph = await reads.LoadGraphAsync(board.Id, default);
        graph.ShouldNotBeNull();
        graph.Project.Name.ShouldBe(project.Name);
        graph.Columns.Count.ShouldBe(2);
        (await reads.ListColumnsAsync(board.Id, default)).Select(column => column.StateKey)
            .ShouldBe(["backlog", "done"]);
    }
}
