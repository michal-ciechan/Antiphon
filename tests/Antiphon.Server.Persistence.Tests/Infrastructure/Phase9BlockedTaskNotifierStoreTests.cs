using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9BlockedTaskNotifierStoreTests
{
    [Test]
    public async Task Digest_channels_blocked_non_specialist_tasks_and_their_events_read_untracked_and_the_add_saves()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 7, 13, 0, 0, DateTimeKind.Utc);
        ChatChannel Channel(bool digest) => new()
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = Guid.NewGuid().ToString("N"),
            DigestEnabled = digest, CreatedAt = now, UpdatedAt = now,
        };
        var digest = Channel(true);
        db.ChatChannels.AddRange(digest, Channel(false));
        var blocked = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        var blockedCheck = Phase9Rows.Task(now, role: AgentTaskRole.Check, status: AgentTaskStatus.Blocked);
        var working = Phase9Rows.Task(now, status: AgentTaskStatus.Working);
        db.AgentTasks.AddRange(blocked, blockedCheck, working);
        AgentTaskEvent Event(Guid taskId, AgentTaskEventType type) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = type, Detail = "x", At = now,
        };
        db.AgentTaskEvents.AddRange(Event(blocked.Id, AgentTaskEventType.Blocked), Event(working.Id, AgentTaskEventType.Blocked));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new BlockedTaskNotifierStore(db);

        (await store.ListDigestChannelIdsAsync(default)).ShouldBe([digest.Id]);
        (await store.ListBlockedTasksAsync(default)).Select(t => t.Id).ShouldBe([blocked.Id]);
        (await store.ListEventsAsync([blocked.Id], default)).Select(e => e.Type).ShouldBe([AgentTaskEventType.Blocked]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddEvent(Event(blocked.Id, AgentTaskEventType.HumanNotified));
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();
        (await store.ListEventsAsync(new List<Guid> { blocked.Id }, default)).Count.ShouldBe(2);
    }
}
