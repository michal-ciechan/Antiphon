using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReadinessAndParkingStoreTests
{
    [Test]
    public async Task Readiness_locks_the_task_and_keeps_path_invisible_until_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var task = Phase9Rows.Task(DateTime.UtcNow, status: AgentTaskStatus.Queued);
        task.RunnerId = "remote";
        task.WorktreePath = "/server/checkout";
        writer.AgentTasks.Add(task);
        await writer.SaveChangesAsync();
        var store = new RemoteWorkspaceReadinessStore(writer);
        await using var transaction = await new EfUnitOfWork(writer).BeginAsync(default, joinExisting: false);
        (await store.ReadLockedTaskAsync(task.Id, default))!.WorktreePath.ShouldBe(task.WorktreePath);
        await using (var connection = new NpgsqlConnection(schema.ConnectionString))
        {
            await connection.OpenAsync();
            await using var competing = connection.CreateCommand();
            competing.CommandText = """SELECT 1 FROM "AgentTasks" WHERE "Id" = @id FOR UPDATE NOWAIT""";
            competing.Parameters.AddWithValue("id", task.Id);
            (await Should.ThrowAsync<PostgresException>(() => competing.ExecuteScalarAsync())).SqlState
                .ShouldBe(PostgresErrorCodes.LockNotAvailable);
        }
        await store.RecordPathAsync(task.Id, task.Attempt, "remote", "/remote/slot", false, "slot", 3, default);
        var observer = new RemoteWorkspaceReadinessStore(reader);
        (await observer.ReadReadyTaskAsync(task.Id, task.Attempt, task.RunnerId, default)).ShouldBeNull();
        await transaction.CommitAsync(default);

        (await observer.ReadReadyTaskAsync(task.Id, task.Attempt, task.RunnerId, default))!.Id.ShouldBe(task.Id);
        await using var inspect = await new EfUnitOfWork(reader).BeginAsync(default);
        var row = (await observer.ReadLockedTaskAsync(task.Id, default))!;
        row.WorktreePath.ShouldBe("/server/checkout");
        row.RemoteWorkspaceSlotGeneration.ShouldBe(3);
    }

    [Test]
    public async Task Parking_transition_cas_preserves_evidence_and_prior_timestamps()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        var task = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        var park = new AgentTaskPark { Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt,
            BlockEventId = Guid.NewGuid(), State = AgentTaskParkState.Published, Revision = 2,
            PublishedAt = now.AddHours(-1), ReportDigest = "evidence", CreatedAt = now.AddHours(-2),
            UpdatedAt = now.AddHours(-1), BlockedAt = now.AddHours(-2) };
        db.AgentTasks.Add(task);
        var store = new BlockedTaskParkingStore(db);
        store.AddPark(park);
        await new EfUnitOfWork(db).SaveAsync(default);

        (await store.TransitionAsync(park.Id, 1, AgentTaskParkState.Published, AgentTaskParkState.ReleasePending,
            "park_release", now, null, default)).ShouldBe(0);
        (await store.TransitionAsync(park.Id, 2, AgentTaskParkState.Published, AgentTaskParkState.ReleasePending,
            "park_release", now, null, default)).ShouldBe(1);
        var saved = (await store.ReadEpisodeAsync(task.Id, task.Attempt, park.BlockEventId, default))!;
        saved.Revision.ShouldBe(3);
        saved.State.ShouldBe(AgentTaskParkState.ReleasePending);
        saved.PublishedAt.ShouldBe(park.PublishedAt);
        saved.ReleasePendingAt.ShouldBe(now);
        saved.ReportDigest.ShouldBe("evidence");
    }
}
