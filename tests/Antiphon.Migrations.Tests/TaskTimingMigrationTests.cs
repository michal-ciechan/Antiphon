using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
[MigrationTarget(Identity)]
public sealed class TaskTimingMigrationTests
{
    private const string Target = "20261223063213_AddTaskTimingSummaries";
    private const string Identity = "20261223103828_AddDurableTaskTimingIdentity";

    [Test]
    public async Task UpgradePreservesTasks(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var now = DateTime.UtcNow;
        AgentTask TaskRow(string title)
        {
            var id = Guid.NewGuid();
            return new() { Id = id, RootTaskId = id, Title = title, CreatedAt = now };
        }

        var original = TaskRow("pre-upgrade timing task");
        await MigrationDatabase.InsertAsync(db, ct, original,
            new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = original.Id, Detail = "retained", At = now });
        var before = await ImagesAsync(db, ct);
        await db.Database.MigrateAsync(Target, ct);
        await using var upgraded = MigrationDatabase.Open(schema.ConnectionString);
        (await upgraded.AgentTasks.SingleAsync(t => t.Id == original.Id, ct)).Title.ShouldBe(original.Title);
        (await ImagesAsync(upgraded, ct)).ShouldBe(before);
        await MigrationDatabase.InsertAsync(upgraded, ct, new TaskTimingSummary
            { TaskId = original.Id, StartedAt = now, UpdatedAt = now, Payload = "[]" });
        await upgraded.Database.MigrateAsync(Identity, ct);
        var oldEvent = await upgraded.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == original.Id, ct);
        oldEvent.Detail.ShouldBe("retained");
        oldEvent.TimingAttempt.ShouldBeNull();
        oldEvent.TimingSessionId.ShouldBeNull();
        (await upgraded.TaskTimingSummaries.SingleAsync(s => s.TaskId == original.Id, ct)).DroppedObservations.ShouldBe(0L);
        var prune = TaskRow("old writer");
        await MigrationDatabase.InsertAsync(upgraded, ct, prune);
        upgraded.TaskTimingSummaries.Add(new() { TaskId = prune.Id, StartedAt = now, UpdatedAt = now, Payload = "[]" });
        await upgraded.SaveChangesAsync(ct);
        (await upgraded.AgentTasks.Where(t => t.Id == prune.Id).ExecuteDeleteAsync(ct)).ShouldBe(1);
        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        (await read.TaskTimingSummaries.CountAsync(t => t.TaskId == prune.Id, ct)).ShouldBe(1);
        var indexes = await read.Database.SqlQuery<string>($"""
            SELECT indexdef AS "Value" FROM pg_indexes WHERE tablename = 'TaskTimingSummaries' AND schemaname = current_schema()
            """).ToListAsync(ct);
        indexes.ShouldContain(i => i.Contains("UNIQUE INDEX") && i.Contains("(\"TaskId\")"));
        indexes.ShouldContain(i => i.Contains("(\"ProjectId\", \"UpdatedAt\")"));
    }

    private static Task<List<string>> ImagesAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT row_to_json(t)::text AS "Value" FROM "AgentTasks" t
            UNION ALL SELECT row_to_json(e)::text FROM "AgentTaskEvents" e ORDER BY 1
            """).ToListAsync(ct);
}
