using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskCardBinderStoreTests
{
    [Test]
    public async Task Card_reads_project_id_and_identifier_and_the_scope_walk_resolves_from_the_inherited_board()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var sibling = await Phase9Rows.AddCardAsync(db, boardId, "CARD-0002");
        await Phase9Rows.BoardWithCardAsync(db, "CARD-0002");
        db.ChangeTracker.Clear();
        var store = new AgentTaskCardBinderStore(db);

        (await store.FindInheritedCardAsync(cardId, default)).ShouldBe(new AgentTaskBoundCardRow(cardId, "CARD-0001"));
        (await store.FindCardByIdAsync(sibling, default)).ShouldBe(new AgentTaskBoundCardRow(sibling, "CARD-0002"));
        (await store.FindCardByIdAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindInheritedCardAsync(Guid.NewGuid(), default)).ShouldBeNull();

        var scoped = await store.ResolveIdentifierAsync(
            "CARD-0002", new CardScopeContext(null, cardId, null, Path.GetTempPath()), default);
        scoped.Match.ShouldNotBeNull().Id.ShouldBe(sibling);
        scoped.Match.BoardId.ShouldBe(boardId);
        var unscoped = await store.ResolveIdentifierAsync(
            "CARD-0002", new CardScopeContext(null, null, null, Path.GetTempPath()), default);
        unscoped.Match.ShouldBeNull();
        unscoped.Candidates.Count.ShouldBe(2);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
