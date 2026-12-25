using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DeliverableBundleStoreTests
{
    [Test]
    public async Task Card_identifier_read_is_untracked_and_the_workspace_ports_are_the_context_ports()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-3931");
        db.ChangeTracker.Clear();
        var store = new DeliverableBundleStore(db);

        (await store.FindCardIdentifierAsync(cardId, default)).ShouldBe("CARD-3931");
        (await store.FindCardIdentifierAsync(Guid.NewGuid(), default)).ShouldBeNull();
        store.Workspaces.ShouldBeOfType<TaskWorkspaceContextStore>();
        store.Work.ShouldBeOfType<EfUnitOfWork>();
        store.RowLocks.ShouldBeOfType<EfRowLocks>();
        store.Work.InTransaction.ShouldBeFalse();
        await using (var tx = await store.Work.BeginAsync(default))
        {
            db.Database.CurrentTransaction.ShouldNotBeNull("the unit of work is the store's context");
            await tx.RollbackAsync(default);
        }
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
