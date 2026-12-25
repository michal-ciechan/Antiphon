using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskInputStoreTests
{
    [Test]
    public async Task Only_a_refined_or_replied_event_of_the_task_with_a_body_is_read_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        var other = Phase9Rows.Task(now);
        db.AgentTasks.AddRange(task, other);
        var recipient = Guid.NewGuid();
        AgentTaskEvent Event(AgentTask owner, AgentTaskEventType type, string? body) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = owner.Id, AgentSessionId = recipient, Type = type, InputBody = body, At = now,
        };
        var refined = Event(task, AgentTaskEventType.Refined, "refine body");
        var replied = Event(task, AgentTaskEventType.Replied, "reply body");
        var noBody = Event(task, AgentTaskEventType.Replied, null);
        var otherType = Event(task, AgentTaskEventType.Warning, "warning body");
        var otherTask = Event(other, AgentTaskEventType.Refined, "other body");
        db.AgentTaskEvents.AddRange(refined, replied, noBody, otherType, otherTask);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskInputStore(db);

        (await store.FindInputAsync(task.Id, refined.Id, default)).ShouldBe(new AgentTaskInputRow(recipient, "refine body"));
        (await store.FindInputAsync(task.Id, replied.Id, default)).ShouldBe(new AgentTaskInputRow(recipient, "reply body"));
        (await store.FindInputAsync(task.Id, noBody.Id, default)).ShouldBeNull();
        (await store.FindInputAsync(task.Id, otherType.Id, default)).ShouldBeNull();
        (await store.FindInputAsync(task.Id, otherTask.Id, default)).ShouldBeNull();
        (await store.FindInputAsync(other.Id, otherTask.Id, default)).ShouldNotBeNull().InputBody.ShouldBe("other body");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
