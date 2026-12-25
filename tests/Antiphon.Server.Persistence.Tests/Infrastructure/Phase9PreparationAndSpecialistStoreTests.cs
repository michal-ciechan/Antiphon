using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PreparationAndSpecialistStoreTests
{
    [Test]
    public async Task Preparation_failure_increment_uses_the_current_row_and_leaves_other_tasks_alone()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now, status: AgentTaskStatus.Queued);
        var other = Phase9Rows.Task(now, status: AgentTaskStatus.Queued);
        writer.AddRange(task, other);
        await writer.SaveChangesAsync();

        var store = new EfRemoteWorkspacePreparationStore(writer);
        var readStore = new EfRemoteWorkspacePreparationStore(observer);
        var unit = new EfUnitOfWork(writer);
        var stale = await store.FindTaskAsync(task.Id, default);
        stale.ShouldNotBeNull().RemotePrepFailures.ShouldBe(0);
        await readStore.IncrementFailureAsync(task.Id, now.AddSeconds(30), default);

        var entry = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Warning,
            At = now, Detail = "test preparation failure",
        };
        store.AddEvent(entry);
        await unit.SaveAsync(default);

        var notBefore = DateTime.UnixEpoch.AddSeconds(2_000_000_000);
        await store.IncrementFailureAsync(task.Id, notBefore, default);
        var current = (await readStore.FindTaskAsync(task.Id, default)).ShouldNotBeNull();
        current.RemotePrepFailures.ShouldBe(2);
        current.DispatchNotBeforeAt.ShouldBe(notBefore);
        (await readStore.FindTaskAsync(other.Id, default)).ShouldNotBeNull().RemotePrepFailures.ShouldBe(0);
        (await observer.AgentTaskEvents.FindAsync(entry.Id)).ShouldNotBeNull().Detail.ShouldBe(entry.Detail);
    }

    [Test]
    public async Task Specialist_request_cancellation_is_guarded_and_visible_only_after_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var owner = new Agent
        {
            Id = Guid.NewGuid(), Name = "Check", Slug = "phase9-check", WorkingDirectory = Path.GetTempPath(),
            Details = "Phase 9", Status = AgentStatus.Idle, ModelLevel = AgentModelLevel.Low, AlwaysOn = true,
            CreatedAt = now, UpdatedAt = now,
        };
        var task = Phase9Rows.Task(now);
        writer.AddRange(owner, task);
        var store = new EfSpecialistRequestStore(writer);
        var readStore = new EfSpecialistRequestStore(observer);
        var request = new SpecialistRequest
        {
            Id = Guid.NewGuid(), AgentId = owner.Id, CheckedTaskId = task.Id, CheckNumber = 1,
            Purpose = SpecialistRequestPurpose.Check, Status = SpecialistRequestStatus.Pending,
            StartedAt = now, DeadlineAt = now.AddMinutes(1), Title = "Check", Facts = "Checks passed.",
        };
        store.Add(request);
        await writer.SaveChangesAsync();

        await using var transaction = await new EfUnitOfWork(writer).BeginAsync(default, joinExisting: false);
        (await new EfRowLocks(writer).LockAsync<Agent>(owner.Id, default)).ShouldBeTrue();
        (await store.CancelRequestAsync(request.Id, SpecialistAttemptOutcome.Disabled, now, default)).ShouldBe(1);
        (await store.CancelRequestAsync(request.Id, SpecialistAttemptOutcome.Disabled, now, default)).ShouldBe(0);
        (await readStore.FindCheckAsync(task.Id, 1, default)).ShouldNotBeNull().Status.ShouldBe(SpecialistRequestStatus.Pending);
        await transaction.CommitAsync(default);
        (await readStore.FindCheckAsync(task.Id, 1, default)).ShouldNotBeNull().Status.ShouldBe(SpecialistRequestStatus.Canceled);
    }
}
