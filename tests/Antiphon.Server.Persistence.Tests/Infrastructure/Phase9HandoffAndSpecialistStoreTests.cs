using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HandoffAndSpecialistStoreTests
{
    [Test]
    public async Task Handoff_action_reloads_the_committed_observation_after_locking()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        var completed = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Completed,
            At = task.CompletedAt!.Value,
        };
        writer.AddRange(task, completed);
        var action = new PipelineHandoffAction
        {
            Id = Guid.NewGuid(), PredecessorTaskId = task.Id, Attempt = task.Attempt,
            SettlementEventId = completed.Id, NextStage = AgentTaskRole.Code, CreatedAt = now, ReasonCode = "eligible",
        };
        var writerStore = new PipelineHandoffActionStore(writer);
        writerStore.TrackNewAction(action);
        await writer.SaveChangesAsync();

        var readerStore = new PipelineHandoffActionStore(observer);
        var request = new PipelineHandoffActionRequest(task.Attempt, completed.Id, AgentTaskRole.Code, 0, "eligible", "ready");
        await using var transaction = await new EfUnitOfWork(observer).BeginAsync(default);
        var tracked = (await readerStore.FindTrackedActionAsync(task.Id, request, default)).ShouldNotBeNull();
        action.ReasonCode = "consumed";
        writerStore.AddObservation(new PipelineHandoffObservation
        {
            Id = Guid.NewGuid(), ActionId = action.Id, Sequence = 1, ReasonCode = "consumed",
            Detail = "accepted", ObservedAt = now,
        });
        await writer.SaveChangesAsync();

        (await new EfRowLocks(observer).LockAsync<PipelineHandoffAction>(action.Id, default)).ShouldBeTrue();
        tracked.ReasonCode.ShouldBe("eligible");
        await readerStore.ReloadAsync(tracked, default);
        tracked.ReasonCode.ShouldBe("consumed");
        (await readerStore.FindLatestObservationAsync(action.Id, default)).ShouldNotBeNull().Sequence.ShouldBe(1);
        await transaction.CommitAsync(default);
    }

    [Test]
    public async Task Specialist_save_commits_the_queued_task_and_created_event_together()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now, role: AgentTaskRole.Distill, status: AgentTaskStatus.Queued);
        var created = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Created, At = now,
        };
        var store = new SpecialistTaskStore(writer);
        var unitOfWork = new EfUnitOfWork(writer);
        await using var transaction = await unitOfWork.BeginAsync(default);
        store.AddRun(task, created);
        await unitOfWork.SaveAsync(default);
        var readStore = new SpecialistTaskStore(observer);
        (await readStore.FindTaskAsync(task.Id, default)).ShouldBeNull();
        (await observer.AgentTaskEvents.FindAsync(created.Id)).ShouldBeNull();

        await transaction.CommitAsync(default);
        (await readStore.FindTaskAsync(task.Id, default)).ShouldNotBeNull().Status.ShouldBe(AgentTaskStatus.Queued);
        (await observer.AgentTaskEvents.FindAsync(created.Id)).ShouldNotBeNull().AgentTaskId.ShouldBe(task.Id);
    }
}
