using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9InterimVerificationStoreTests
{
    [Test]
    public async Task Owner_reload_observes_the_update_committed_by_the_prior_row_lock_holder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        var owner = Phase9Rows.Task(DateTime.UtcNow);
        writer.AgentTasks.Add(owner);
        await writer.SaveChangesAsync();

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        await using var contender = new AppDbContext(options);
        var store = new InterimVerificationStore(contender);
        var cached = await contender.AgentTasks.SingleAsync(t => t.Id == owner.Id, ct);
        cached.LandRequestedAt.ShouldBeNull();

        await using var writerTransaction = await new EfUnitOfWork(writer).BeginAsync(ct);
        await writer.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {owner.Id} FOR UPDATE", ct);
        owner.LandRequestedAt = DateTime.UtcNow;
        await writer.SaveChangesAsync(ct);

        await using var contenderTransaction = await new EfUnitOfWork(contender).BeginAsync(ct);
        var locked = new EfRowLocks(contender).LockAsync<AgentTask>(owner.Id, ct);
        await Task.WhenAny(locked, Task.Delay(TimeSpan.FromMilliseconds(150), ct));
        locked.IsCompleted.ShouldBeFalse();
        await writerTransaction.CommitAsync(ct);

        (await locked).ShouldBeTrue();
        var reloaded = await store.ReloadOwnerAsync(owner.Id, ct);
        reloaded.ShouldBeSameAs(cached);
        reloaded.LandRequestedAt.ShouldNotBeNull();
    }
}
