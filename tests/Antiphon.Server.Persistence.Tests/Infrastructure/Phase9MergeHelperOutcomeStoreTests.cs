using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9MergeHelperOutcomeStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Owner_and_request_reads_are_tracked_and_filtered_and_the_staged_rows_save()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var owner = Phase9Rows.Task(At, status: AgentTaskStatus.Blocked);
        var unrequested = Phase9Rows.Task(At, status: AgentTaskStatus.Blocked);
        var working = Phase9Rows.Task(At, status: AgentTaskStatus.Working);
        AgentTaskLandRequest Request(Guid taskId, LandRequestState state, bool pending) => new()
        {
            Id = Guid.NewGuid(), TaskId = taskId, State = state, IsPending = pending, RequestedAt = At,
            LastEvaluatedAt = At, LastProgressAt = At,
        };
        var request = Request(owner.Id, LandRequestState.NeedsResolution, true);
        var settled = Request(owner.Id, LandRequestState.NeedsResolution, false);
        var queued = Request(unrequested.Id, LandRequestState.Queued, true);
        owner.CurrentLandRequestId = request.Id;
        working.CurrentLandRequestId = request.Id;
        db.AddRange(owner, unrequested, working, request, settled, queued);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new MergeHelperOutcomeStore(db);

        var found = (await store.FindBlockedOwnerAsync(owner.Id, default)).ShouldNotBeNull();
        db.Entry(found).State.ShouldBe(EntityState.Unchanged);
        (await store.FindBlockedOwnerAsync(unrequested.Id, default)).ShouldBeNull("no current land request");
        (await store.FindBlockedOwnerAsync(working.Id, default)).ShouldBeNull("not Blocked");
        var unresolved = (await store.FindUnresolvedRequestAsync(request.Id, default)).ShouldNotBeNull();
        db.Entry(unresolved).State.ShouldBe(EntityState.Unchanged);
        (await store.FindUnresolvedRequestAsync(settled.Id, default)).ShouldBeNull("not pending");
        (await store.FindUnresolvedRequestAsync(queued.Id, default)).ShouldBeNull("not NeedsResolution");

        var conflict = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = owner.Id, Type = AgentTaskEventType.Conflicted, Detail = "d", At = At,
            LandRequestId = request.Id,
        };
        store.AddEvent(conflict);
        store.AddLandNotification(new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = owner.Id, RequestId = request.Id, SourceEventId = conflict.Id, Body = "b",
            Kind = LandNotificationKind.Conflict, State = LandNotificationState.Queued, CreatedAt = At, NextAttemptAt = At,
        });
        await db.SaveChangesAsync();
        (await db.AgentTaskLandNotifications.CountAsync(n => n.RequestId == request.Id)).ShouldBe(1);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == owner.Id)).ShouldBe(1);
    }
}
