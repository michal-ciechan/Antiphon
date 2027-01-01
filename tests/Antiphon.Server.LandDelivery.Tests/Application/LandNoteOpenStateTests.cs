using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2941. The reconcile pages and the delivery-failure read name the open states, so that the
/// state index can seek them. A state added later is open here until it is listed as finished,
/// and then this test asks for it in those reads.
/// </summary>
[Category("Integration")]
public sealed class LandNoteOpenStateTests
{
    private static readonly LandNotificationState[] Finished =
    [
        LandNotificationState.Confirmed, LandNotificationState.NotRequired,
        LandNotificationState.LegacyUnverified, LandNotificationState.Canceled,
    ];

    [Test]
    public async Task Every_state_that_is_not_finished_is_reconciled()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "open states", Goal = "Do the thing.",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared, WorkingDirectory = Path.GetTempPath(),
            Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.None, CreatedAt = now,
        };
        db.AgentTasks.Add(task);
        var states = new Dictionary<Guid, LandNotificationState>();
        foreach (var state in Enum.GetValues<LandNotificationState>())
        {
            var source = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.LandRequested, At = now,
            };
            var note = new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id, Body = "note",
                Kind = LandNotificationKind.DeliveryFailure, State = state, CreatedAt = now, NextAttemptAt = now,
            };
            db.AddRange(source, note);
            states[note.Id] = state;
        }

        await db.SaveChangesAsync();
        var open = Enum.GetValues<LandNotificationState>().Except(Finished).ToArray();

        (await StatesAsync(LandNotificationReconcileQueries.DueNoteIds(db, now))).ShouldBe(open, ignoreOrder: true);
        (await StatesAsync(LandNotificationReconcileQueries.DueNoteIdsAfter(db, now, Guid.Empty)))
            .ShouldBe(open, ignoreOrder: true);
        var store = new AgentTaskDispatcherStore(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        (await store.ListDueDeliveryFailureIdsAsync(now, default)).Select(id => states[id])
            .ShouldBe(open, ignoreOrder: true);

        async Task<List<LandNotificationState>> StatesAsync(IAsyncEnumerable<Guid> ids)
        {
            var found = new List<LandNotificationState>();
            await foreach (var id in ids)
                found.Add(states[id]);
            return found;
        }
    }
}
