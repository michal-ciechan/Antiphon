using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ScheduledDelegatesStoreTests
{
    [Test]
    public async Task A_task_is_open_until_it_succeeds_fails_or_is_canceled_and_a_missing_one_is_not_open()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var statuses = Enum.GetValues<AgentTaskStatus>();
        var tasks = statuses.Select(status => Phase9Rows.Task(at, status: status)).ToList();
        db.AgentTasks.AddRange(tasks);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new ScheduledDelegatesStore(db);
        foreach (var task in tasks)
            (await store.IsTaskOpenAsync(task.Id, default)).ShouldBe(
                task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled),
                task.Status.ToString());
        (await store.IsTaskOpenAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
