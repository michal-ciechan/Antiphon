using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ScheduleStoreTests
{
    [Test]
    public async Task A_due_claim_can_be_rolled_back_and_a_stale_claim_updates_no_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var ct = CancellationToken.None;
        var due = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var now = due.AddMinutes(1);
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(), Name = "once", TimeZoneId = "UTC", Repeat = ScheduleRepeat.Once,
            NextFireAt = due, FireAt = due, CreatedAt = due, UpdatedAt = due,
        };
        await using (var db = new AppDbContext(options))
        {
            var store = new ScheduleStore(db);
            store.Add(schedule);
            await new EfUnitOfWork(db).SaveAsync(ct);
        }

        await using var claims = new AppDbContext(options);
        var claimStore = new ScheduleStore(claims);
        var work = new EfUnitOfWork(claims);
        var original = (await claimStore.ListDueAsync(now, ct)).ShouldHaveSingleItem();
        await using (var transaction = await work.BeginAsync(ct, joinExisting: false))
        {
            (await claimStore.ClaimAsync(schedule.Id, 0, due, 1, null, now, false, ct)).ShouldBe(1);
            await transaction.RollbackAsync(ct);
        }

        (await claimStore.ListDueAsync(now, ct)).ShouldHaveSingleItem().FireCount.ShouldBe(0);
        await using (var transaction = await work.BeginAsync(ct, joinExisting: false))
        {
            (await claimStore.ClaimAsync(schedule.Id, 0, due, 1, null, now, false, ct)).ShouldBe(1);
            await transaction.CommitAsync(ct);
        }

        (await claimStore.ClaimAsync(schedule.Id, original.FireCount, original.NextFireAt, 1, null, now, false, ct))
            .ShouldBe(0);
        var stored = (await claimStore.FindDetachedAsync(schedule.Id, ct)).ShouldNotBeNull();
        (await claimStore.FindTargetsAsync(schedule.Id, ct)).ShouldNotBeNull().Id.ShouldBe(schedule.Id);
        stored.FireCount.ShouldBe(1);
        stored.NextFireAt.ShouldBeNull();
        stored.ConcurrencyToken.ShouldNotBe(schedule.ConcurrencyToken);
    }
}
