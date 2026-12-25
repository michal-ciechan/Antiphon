using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskLandRequestStoreTests
{
    [Test]
    public async Task Reload_restores_tracked_rows_and_operation_and_event_commit_with_the_request()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        var token = task.ConcurrencyToken;
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, State = LandRequestState.Queued, IsPending = true,
            RequestedAt = now, LastEvaluatedAt = now, LastProgressAt = now,
        };
        var previous = Phase9Rows.Landing(task.Id, LandPhase.Verified, now);
        db.AddRange(task, request, previous);
        await db.SaveChangesAsync();

        var store = new AgentTaskLandRequestStore(db);
        var work = new EfUnitOfWork(db);
        await using var transaction = await work.BeginAsync(default);
        (await new EfRowLocks(db).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();

        task.ConcurrencyToken = Guid.NewGuid();
        request.IsPending = false;
        previous.LastReason = "unsaved";
        await store.ReloadAsync(task, default);
        await store.ReloadAsync(request, default);
        await store.ReloadAsync(previous, default);
        task.ConcurrencyToken.ShouldBe(token);
        request.IsPending.ShouldBeTrue();
        previous.LastReason.ShouldBeNull();

        previous.Active = false;
        await work.SaveAsync(default);
        var operation = Phase9Rows.Landing(task.Id, LandPhase.Verified, now);
        store.AddOperation(operation);
        request.LandingOperationId = operation.Id;
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, LandRequestId = request.Id,
            Type = AgentTaskEventType.SourceAdopted, Detail = "Adopted", At = now,
        });
        await work.SaveAsync(default);
        (await reader.AgentTaskLandings.AnyAsync(row => row.Id == operation.Id)).ShouldBeFalse();
        await transaction.CommitAsync(default);

        (await reader.AgentTaskLandRequests.SingleAsync()).LandingOperationId.ShouldBe(operation.Id);
        (await reader.AgentTaskEvents.SingleAsync()).LandRequestId.ShouldBe(request.Id);
    }
}
