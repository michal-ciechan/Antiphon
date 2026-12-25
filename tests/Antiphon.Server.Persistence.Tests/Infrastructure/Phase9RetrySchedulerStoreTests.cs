using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RetrySchedulerStoreTests
{
    [Test]
    public async Task GetOrCreate_saves_a_new_tracked_schedule_once_and_then_returns_the_stored_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        db.ChangeTracker.Clear();

        var store = new RetrySchedulerStore(db);
        var created = await store.GetOrCreateAsync(cardId, default);
        created.CardId.ShouldBe(cardId);
        created.AttemptCount.ShouldBe(0);
        db.Entry(created).State.ShouldBe(EntityState.Unchanged);

        created.AttemptCount = 2;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var again = await store.GetOrCreateAsync(cardId, default);
        again.Id.ShouldBe(created.Id);
        again.AttemptCount.ShouldBe(2);
        db.Entry(again).State.ShouldBe(EntityState.Unchanged);
        (await db.RetrySchedules.CountAsync(r => r.CardId == cardId)).ShouldBe(1);
    }
}
