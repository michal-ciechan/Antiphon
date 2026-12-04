using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ParkAndLandNotificationStoreTests
{
    [Test]
    public async Task Park_intent_checks_revision_and_becomes_visible_at_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UnixEpoch;
        var task = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        var park = new AgentTaskPark
        {
            Id = Guid.NewGuid(), TaskId = task.Id, BlockEventId = Guid.NewGuid(), Revision = 7,
            State = AgentTaskParkState.Held, HeldFromState = AgentTaskParkState.Requested, NextAttemptAt = now,
            CreatedAt = now, UpdatedAt = now,
        };
        writer.AddRange(task, park);
        await writer.SaveChangesAsync();

        var store = new TaskParkPublicationStore(writer);
        var readStore = new TaskParkPublicationStore(observer);
        await using var transaction = await new EfUnitOfWork(writer).BeginAsync(default, joinExisting: false);
        (await new EfRowLocks(writer).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
        (await store.RequestAsync(park.Id, 7, "repo", "endpoint", now.AddSeconds(1), default)).ShouldBe(1);
        (await store.RequestAsync(park.Id, 7, "stale", "stale", now.AddSeconds(2), default)).ShouldBe(0);
        (await readStore.ReadParkAsync(park.Id, default)).ShouldNotBeNull().State.ShouldBe(AgentTaskParkState.Held);
        await transaction.CommitAsync(default);

        var saved = (await readStore.ReadParkAsync(park.Id, default)).ShouldNotBeNull();
        saved.Revision.ShouldBe(8);
        saved.State.ShouldBe(AgentTaskParkState.Requested);
        saved.HeldFromState.ShouldBeNull();
        saved.NextAttemptAt.ShouldBeNull();
        saved.RepositoryIdentity.ShouldBe("repo");
        saved.EndpointFingerprint.ShouldBe("endpoint");
    }

    [Test]
    public async Task Land_note_reload_keeps_the_tracked_instance_and_reads_the_committed_revision()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UnixEpoch;
        var task = Phase9Rows.Task(now);
        var source = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.LandRefused, At = now,
        };
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id, Body = "land note",
            Kind = LandNotificationKind.Outcome, State = LandNotificationState.Queued,
            CreatedAt = now, NextAttemptAt = now,
        };
        writer.AddRange(task, source, note);
        await writer.SaveChangesAsync();

        var store = new LandNotificationStore(observer);
        var tracked = await store.LoadNoteAsync(note.Id, default);
        var revision = Guid.NewGuid();
        await writer.AgentTaskLandNotifications.Where(n => n.Id == note.Id).ExecuteUpdateAsync(set => set
            .SetProperty(n => n.State, LandNotificationState.DestinationUnavailable)
            .SetProperty(n => n.ConcurrencyToken, revision));

        var reloaded = await store.LoadNoteAsync(note.Id, default);
        ReferenceEquals(tracked, reloaded).ShouldBeTrue();
        reloaded.ConcurrencyToken.ShouldBe(revision);
        reloaded.State.ShouldBe(LandNotificationState.DestinationUnavailable);
        reloaded.LastErrorCode = "destination_unavailable";
        await new EfUnitOfWork(observer).SaveAsync(default);
        (await writer.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id))
            .LastErrorCode.ShouldBe("destination_unavailable");
    }
}
