using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardSiblingInspectionStoreTests
{
    [Test]
    public async Task Project_base_branch_and_card_identifier_reads_are_untracked_and_null_when_missing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9111");
        var project = db.Projects.Single();
        project.BaseBranch = "develop";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CardSiblingInspectionStore(db);

        (await store.FindProjectBaseBranchAsync(project.Id, default)).ShouldBe("develop");
        (await store.FindProjectBaseBranchAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindCardIdentifierAsync(cardId, default)).ShouldBe("CARD-9111");
        (await store.FindCardIdentifierAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindCardIdentifierAsync(null, default)).ShouldBeNull();
        store.Inventory.ShouldBeOfType<CardSiblingInventoryStore>();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
