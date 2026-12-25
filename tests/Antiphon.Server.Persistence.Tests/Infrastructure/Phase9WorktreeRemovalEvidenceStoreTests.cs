using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WorktreeRemovalEvidenceStoreTests
{
    [Test]
    public async Task Removal_lock_returns_a_tracked_row_and_fences_competing_updates_until_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var seed = new AppDbContext(options);
        var at = DateTime.UnixEpoch.AddDays(1);
        var task = Phase9Rows.Task(at);
        seed.AgentTasks.Add(task);
        await seed.SaveChangesAsync();

        await using var owner = new AppDbContext(options);
        await using var other = new AppDbContext(options);
        var work = new EfUnitOfWork(owner);
        await using var transaction = await work.BeginAsync(default, joinExisting: false);
        var store = new WorktreeRemovalEvidenceStore(owner);
        var locked = (await store.LockTaskForRemovalAsync(task.Id, default)).ShouldNotBeNull();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var update = other.AgentTasks.Where(t => t.Id == task.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Title, "competing update"), deadline.Token);
        try
        {
            await Task.Delay(250, deadline.Token);
            update.IsCompleted.ShouldBeFalse();
            locked.VerificationCleanupStartedAt = at;
            await work.SaveAsync(default);
            (await new WorktreeRemovalEvidenceStore(seed).ReadTaskAsync(task.Id, default))!
                .VerificationCleanupStartedAt.ShouldBeNull();
        }
        finally
        {
            await transaction.CommitAsync(default);
            await update;
        }
        (await store.ReadTaskAsync(task.Id, default))!.VerificationCleanupStartedAt.ShouldBe(at);
    }
}
