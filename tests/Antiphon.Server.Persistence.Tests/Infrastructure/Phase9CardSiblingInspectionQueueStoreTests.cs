using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CardSiblingInspectionQueueStoreTests
{
    [Test]
    public async Task Task_read_is_untracked_and_null_when_missing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(DateTime.UtcNow);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CardSiblingInspectionQueueStore(db);

        (await store.FindTaskAsync(task.Id, default)).ShouldNotBeNull().Title.ShouldBe("phase9");
        (await store.FindTaskAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
