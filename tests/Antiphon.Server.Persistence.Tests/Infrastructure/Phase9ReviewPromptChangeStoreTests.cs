using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewPromptChangeStore"/>, a prompt change request's reads and add, against PostgreSQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewPromptChangeStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_request_is_read_untracked_or_tracked_and_an_add_and_a_tracked_change_are_saved_by_the_unit_of_work()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new ReviewPromptChangeStore(db);
        var record = Phase9ReviewFinalPromptStoreTests.Change(null, "org/one", "shorter", Now);
        store.Add(record);
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.FindAsync(record.Id, default))!.Request.ShouldBe("shorter");
        (await store.FindAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.FindTrackedAsync(record.Id, default);
        tracked.ShouldNotBeNull();
        (await store.FindTrackedAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().Count().ShouldBe(1);
        tracked.Status = "opened";
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();
        (await store.FindAsync(record.Id, default))!.Status.ShouldBe("opened");
    }
}
