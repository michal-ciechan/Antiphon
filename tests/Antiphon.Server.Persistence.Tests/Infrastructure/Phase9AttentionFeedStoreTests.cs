using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the AttentionService feed's historical-land grouping and the open-task status filter,
/// against Postgres. GroupBy plus Take stays one server query.
/// </summary>
[Category("Integration")]
public sealed class Phase9AttentionFeedStoreTests
{
    private static readonly DateTime At = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Historical_land_group_keeps_the_newest_null_request_and_open_tasks_skip_queued()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var landed = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        var refused = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        var working = Phase9Rows.Task(At, status: AgentTaskStatus.Working);
        var queued = Phase9Rows.Task(At, status: AgentTaskStatus.Queued);
        db.AgentTasks.AddRange(landed, refused, working, queued);
        var older = Event(landed.Id, AgentTaskEventType.Landed, At);
        var newest = Event(landed.Id, AgentTaskEventType.Landed, At.AddMinutes(5));
        db.AgentTaskEvents.AddRange(
            older,
            newest,
            Event(landed.Id, AgentTaskEventType.Landed, At.AddMinutes(9), landRequestId: Guid.NewGuid()),
            Event(landed.Id, AgentTaskEventType.Created, At.AddMinutes(8)),
            Event(refused.Id, AgentTaskEventType.LandRefused, At.AddMinutes(1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AttentionStore(db);

        var groups = await store.ListHistoricalLandGroupsAsync([AgentTaskEventType.Landed], visibleLines: 3, default);
        groups.Count.ShouldBe(1);
        groups[0].Count.ShouldBe(2);
        groups[0].Newest.Id.ShouldBe(newest.Id);
        groups[0].Newest.At.ShouldBe(At.AddMinutes(5));

        var open = await store.ListOpenAttentionTasksAsync(default);
        open.Select(t => t.Id).ShouldBe([working.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static AgentTaskEvent Event(Guid taskId, AgentTaskEventType type, DateTime at, Guid? landRequestId = null) => new()
    {
        Id = Guid.NewGuid(),
        AgentTaskId = taskId,
        Type = type,
        Detail = type.ToString(),
        At = at,
        LandRequestId = landRequestId,
    };
}
