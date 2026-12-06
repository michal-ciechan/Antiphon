using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunnerStateStoreTests
{
    [Test]
    public async Task A_new_row_is_added_on_save_and_a_found_row_is_tracked_and_updated_in_place()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = DateTimeOffset.UnixEpoch.AddDays(1);
        await using (var db = new AppDbContext(options))
        {
            var store = new DbRunnerStateStore(db);
            (await store.FindAsync("server2", default)).ShouldBeNull();
            await store.SaveAsync(new SessionRunnerState { RunnerId = "server2", Draining = true, DrainedAt = at, UpdatedAt = at }, default);
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new DbRunnerStateStore(db);
            var row = (await store.FindAsync("server2", default)).ShouldNotBeNull();
            db.Entry(row).State.ShouldBe(EntityState.Unchanged, "the drain row is read tracked");
            row.Draining = false;
            row.DrainReason = "cleared";
            await store.SaveAsync(row, default);
        }

        await using var verify = new AppDbContext(options);
        var saved = (await verify.SessionRunnerStates.AsNoTracking().ToListAsync()).ShouldHaveSingleItem();
        (saved.RunnerId, saved.Draining, saved.DrainReason, saved.DrainedAt).ShouldBe(("server2", false, (string?)"cleared", (DateTimeOffset?)at));
    }
}
