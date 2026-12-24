using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class AgentTaskLandingPersistenceTests
{
    [Test]
    public async Task Protocol_transition_holds_the_task_fence_until_the_caller_rolls_back()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var taskId = Guid.NewGuid();
        var operation = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = taskId, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.AddRange(new AgentTask { Id = taskId, RootTaskId = taskId, CreatedAt = DateTime.UtcNow }, operation);
        await db.SaveChangesAsync();

        var work = new EfUnitOfWork(db);
        var protocol = new AgentTaskLandingProtocol(new AgentTaskLandingProtocolStore(db),
            new LandingProtocolAdmissionReader(db), work, new EfRowLocks(db), null!, null!, null!, null!, TimeProvider.System);
        var transition = typeof(AgentTaskLandingProtocol).GetMethod("TransitionAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await using (await work.BeginAsync(default))
        {
            await (Task)transition.Invoke(protocol, [operation, LandPhase.Refused, CancellationToken.None])!;
            operation.Phase.ShouldBe(LandPhase.Refused);

            // NOWAIT observes the actual cross-connection row lock while the caller owns it.
            var failure = await Should.ThrowAsync<PostgresException>(() => observer.Database
                .ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE NOWAIT"""));
            failure.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            (await observer.AgentTaskLandings.AsNoTracking().SingleAsync()).Phase.ShouldBe(LandPhase.Inspected);
        }

        await observer.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE NOWAIT""");
        (await observer.AgentTaskLandings.AsNoTracking().SingleAsync()).Phase.ShouldBe(LandPhase.Inspected);
    }

    [Test]
    public async Task C448_V31_ConcurrentOperationsAreFenced()
    {
        await using var store = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(store.ConnectionString);
        var id = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentTasks.Add(new AgentTask { Id = id, RootTaskId = id, CreatedAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
            seed.AgentTaskLandings.Add(new AgentTaskLanding
            {
                Id = operationId, TaskId = id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }
        await using (var duplicate = new AppDbContext(options))
        {
            duplicate.AgentTaskLandings.Add(new AgentTaskLanding
            {
                Id = Guid.NewGuid(), TaskId = id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            var error = await Should.ThrowAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
            ((PostgresException)error.InnerException!).SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        }
        await using var first = new AppDbContext(options);
        await using var stale = new AppDbContext(options);
        var a = await first.AgentTaskLandings.SingleAsync(x => x.Id == operationId);
        var b = await stale.AgentTaskLandings.SingleAsync(x => x.Id == operationId);
        a.ConcurrencyToken.ShouldBe(b.ConcurrencyToken);
        a.LastReason = "first";
        a.ConcurrencyToken = Guid.NewGuid();
        await first.SaveChangesAsync();
        b.LastReason = "stale";
        b.ConcurrencyToken = Guid.NewGuid();
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
        await using var observer = new AppDbContext(options);
        (await observer.AgentTaskLandings.SingleAsync(x => x.Id == operationId)).LastReason.ShouldBe("first");
    }

    [Test]
    public async Task C448_V31_LegacyEventsHaveNoLandingOperation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var intact = Guid.NewGuid();
        var missing = Guid.NewGuid();
        foreach (var id in new[] { intact, missing })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTasks" ("Id", "RootTaskId", "Depth", "Title", "Goal", "Kind", "Role",
                    "ModelLevel", "Attempt", "MaxAttempts", "WorkingDirectory", "Ephemeral", "Status", "ReplyTo",
                    "ConcurrencyToken", "CreatedAt", "TokensIn", "TokensOut", "CostUsd", "Workspace", "WorktreeBranch", "WorktreePath")
                VALUES ({id}, {id}, 0, 'legacy', 'legacy fixture', 0, 0, 0, 0, 1, 'fixture', false,
                    {(int)AgentTaskStatus.Succeeded}, 0, {Guid.NewGuid()}, {DateTime.UtcNow}, 0, 0, 0,
                    {(int)WorkspaceMode.Worktree}, 'feat/legacy', {(id == intact ? "intact-fixture" : "missing-fixture")})
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "Type", "Detail", "At")
                VALUES ({Guid.NewGuid()}, {id}, {(int)AgentTaskEventType.Landed}, 'landed pushed worktree removed', {DateTime.UtcNow})
                """);
        }
        await using var observer = new AppDbContext(options);
        (await observer.AgentTasks.CountAsync(t => t.Id == intact || t.Id == missing)).ShouldBe(2);
        (await observer.AgentTasks.Where(t => t.Id == intact || t.Id == missing).Select(t => t.ActiveLandingId).ToListAsync())
            .ShouldAllBe(value => value == null);
        (await observer.AgentTaskLandings.CountAsync()).ShouldBe(0);
        (await observer.AgentTaskEvents.CountAsync(e => (e.AgentTaskId == intact || e.AgentTaskId == missing)
            && e.Type == AgentTaskEventType.Landed)).ShouldBe(2);
        (await observer.AgentTaskEvents.Where(e => e.AgentTaskId == intact || e.AgentTaskId == missing)
            .Select(e => e.LandingOperationId).ToListAsync()).ShouldAllBe(value => value == null);
    }
}
