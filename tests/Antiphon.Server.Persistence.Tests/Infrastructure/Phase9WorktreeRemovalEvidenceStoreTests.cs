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

    [Test]
    public async Task Creation_owner_is_found_by_its_short_id_and_a_recorded_worktree_by_path_or_branch()
    {
        // CARD-2829
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        AgentTask Add(string id)
        {
            var task = Phase9Rows.Task(at);
            task.Id = task.RootTaskId = Guid.Parse(id);
            db.AgentTasks.Add(task);
            return task;
        }
        var first = Add("9abcdef0-0000-0000-0000-000000000000");
        var last = Add("9abcdef0-ffff-ffff-ffff-ffffffffffff");
        Add("9abcdeef-ffff-ffff-ffff-ffffffffffff");
        var alone = Add("9abcdef1-0000-0000-0000-000000000000");
        (alone.WorktreePath, alone.WorktreeBranch) = ("/trees/card-task-9abcdef1", "refs/heads/feat/card-task-9abcdef1");
        await db.SaveChangesAsync();
        var store = new WorktreeRemovalEvidenceStore(db);

        (await store.ReadTasksByShortIdAsync("9abcdef0", default)).Select(t => t.Id).Order().ShouldBe(new[] { first.Id, last.Id }.Order());
        (await store.ReadTasksByShortIdAsync("9abcdef1", default)).ShouldHaveSingleItem().Id.ShouldBe(alone.Id);
        (await store.ReadTasksByShortIdAsync("9abcdef2", default)).ShouldBeEmpty();
        (await store.IsWorktreeRecordedAsync("/TREES/card-task-9abcdef1", "feat/other", default)).ShouldBeTrue("by its folder");
        (await store.IsWorktreeRecordedAsync("/trees/other", "feat/card-task-9ABCDEF1", default)).ShouldBeTrue("by its branch");
        (await store.IsWorktreeRecordedAsync("/trees/other", "feat/other", default)).ShouldBeFalse();
    }
}
