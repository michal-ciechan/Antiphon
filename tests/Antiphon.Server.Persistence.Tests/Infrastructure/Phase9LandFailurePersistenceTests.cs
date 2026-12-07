using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LandFailurePersistenceTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_real_token_conflict_is_recognised_and_its_land_request_and_task_entries_are_summarised()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        var task = Phase9Rows.Task(At);
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, State = LandRequestState.Queued, IsPending = true,
            RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At,
        };
        writer.AddRange(task, request);
        await writer.SaveChangesAsync();

        await using var stale = new AppDbContext(options);
        var staleRequest = await stale.AgentTaskLandRequests.SingleAsync(r => r.Id == request.Id);
        var staleTask = await stale.AgentTasks.SingleAsync(t => t.Id == task.Id);
        var originalRequestToken = staleRequest.ConcurrencyToken;
        var originalTaskToken = staleTask.ConcurrencyToken;
        await writer.AgentTaskLandRequests.Where(r => r.Id == request.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ConcurrencyToken, Guid.NewGuid()));

        var attemptedRequestToken = Guid.NewGuid();
        staleRequest.ConcurrencyToken = attemptedRequestToken;
        staleRequest.IsPending = false;
        var attemptedTaskToken = Guid.NewGuid();
        staleTask.ConcurrencyToken = attemptedTaskToken;
        staleTask.Title = "stale";
        var conflict = await Should.ThrowAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());

        LandFailurePersistence.IsConcurrencyConflict(conflict).ShouldBeTrue();
        LandFailurePersistence.IsSaveFailure(conflict).ShouldBeTrue();
        var summary = LandFailurePersistence.CaptureConcurrency(conflict).ShouldNotBeNull();
        summary.ShouldContain($"entity=AgentTaskLandRequest; row={request.Id:N}; originalToken={originalRequestToken:N}; attemptedToken={attemptedRequestToken:N}");
        foreach (var part in summary.Split(" | "))
            part.ShouldBeOneOf(
                $"entity=AgentTaskLandRequest; row={request.Id:N}; originalToken={originalRequestToken:N}; attemptedToken={attemptedRequestToken:N}",
                $"entity=AgentTask; row={task.Id:N}; originalToken={originalTaskToken:N}; attemptedToken={attemptedTaskToken:N}");
    }

    [Test]
    public async Task A_duplicate_key_is_a_save_failure_but_not_a_conflict()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var task = Phase9Rows.Task(At);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        await using var second = new AppDbContext(options);
        var twin = Phase9Rows.Task(At);
        twin.Id = task.Id;
        twin.RootTaskId = task.Id;
        second.AgentTasks.Add(twin);

        var failure = await Should.ThrowAsync<DbUpdateException>(() => second.SaveChangesAsync());

        LandFailurePersistence.IsConcurrencyConflict(failure).ShouldBeFalse();
        LandFailurePersistence.IsSaveFailure(failure).ShouldBeTrue();
        LandFailurePersistence.CaptureConcurrency(failure).ShouldBeNull();
    }
}
