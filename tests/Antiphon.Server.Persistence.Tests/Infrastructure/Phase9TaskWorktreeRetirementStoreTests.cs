using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskWorktreeRetirementStoreTests
{
    [Test]
    public async Task Active_release_reads_only_its_attempt_and_refreshes_a_detached_snapshot()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var store = new TaskWorktreeRetirementStore(db);
        var work = new EfUnitOfWork(db);
        var now = DateTime.UtcNow;
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Title = "retirement store", Goal = "release", CreatedAt = now,
            Status = AgentTaskStatus.Succeeded, CompletedAt = now, Attempt = 2,
        };
        task.RootTaskId = task.Id;
        db.AgentTasks.Add(task);
        await work.SaveAsync(default);

        var release = new TaskWorktreeRetirement
        {
            Id = Guid.NewGuid(), TaskId = task.Id, TaskAttempt = task.Attempt,
            TerminalStatus = task.Status, TaskCompletedAt = now, ReleasedAt = now, UpdatedAt = now,
            ReleasedTaskRevision = task.ConcurrencyToken,
        };
        await using (var tx = await work.BeginAsync(default))
        {
            (await new EfRowLocks(db).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
            store.AddRelease(release);
            await work.SaveAsync(default);
            await tx.CommitAsync(default);
        }

        (await store.ReadActiveAsync(task.Id, 1, default)).ShouldBeNull();
        var snapshot = await store.ReadActiveAsync(task.Id, task.Attempt, default);
        snapshot.ShouldNotBeNull();
        snapshot.Id.ShouldBe(release.Id);
        snapshot.ShouldNotBeSameAs(release);
        var tracked = await store.FindActiveForUpdateAsync(task.Id, task.Attempt, default);
        tracked.ShouldBeSameAs(release);
        release.Active = false;
        release.State = WorktreeRetirementState.Revoked;
        await work.SaveAsync(default);
        (await store.ReadActiveAsync(task.Id, task.Attempt, default)).ShouldBeNull();
        (await store.RefreshReleaseAsync(snapshot, default)).State.ShouldBe(WorktreeRetirementState.Revoked);
    }
}
