using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HerdrLaunchContextStoreTests
{
    [Test]
    public async Task Card_board_and_pool_project_reads_resolve_the_project_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "HLC-1");
        var projectId = db.Boards.Single(b => b.Id == boardId).ProjectId;
        db.ChangeTracker.Clear();
        var store = new HerdrLaunchContextStore(db);

        (await store.FindCardProjectAsync(cardId, default)).ShouldNotBeNull().Id.ShouldBe(projectId);
        (await store.FindBoardProjectAsync(boardId, default)).ShouldNotBeNull().Id.ShouldBe(projectId);
        (await store.FindProjectAsync(projectId, default)).ShouldNotBeNull().Name.ShouldStartWith("phase9 ");
        (await store.FindCardProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindBoardProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
