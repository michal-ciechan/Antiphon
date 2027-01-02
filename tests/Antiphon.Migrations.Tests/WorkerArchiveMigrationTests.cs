using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class WorkerArchiveMigrationTests
{
    private const string Target = "20270102031251_WorkerArchiveEvidence";

    [Test]
    public async Task Upgrade_preserves_a_stopped_worker_and_leaves_both_stamps_empty(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();
        var worker = new Agent
        {
            Id = Guid.NewGuid(), Name = "worker", Slug = "task-worker", IsPoolDelegate = true,
            Status = AgentStatus.Stopped, UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        await MigrationDatabase.InsertAsync(db, ct, worker);

        await db.Database.MigrateAsync(Target, ct);

        (await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'Agents'
              AND column_name IN ('WorkerArchiveMarkedAt', 'WorkerArchivedAt')
              AND data_type = 'timestamp with time zone' AND is_nullable = 'YES'
            """).SingleAsync(ct)).ShouldBe(2);
        (await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "Agents"
            WHERE "Slug" = {worker.Slug} AND "UpdatedAt" = {worker.UpdatedAt}
              AND "WorkerArchiveMarkedAt" IS NULL AND "WorkerArchivedAt" IS NULL
            """).SingleAsync(ct)).ShouldBe(worker.Id);
        (await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "WorkerTaskEnds" """)
            .SingleAsync(ct)).ShouldBe(0);

        var taskId = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "WorkerTaskEnds" ("TaskId", "AgentId", "WorkCleared") VALUES ({taskId}, {worker.Id}, false)
            """, ct);
        var refused = await Should.ThrowAsync<PostgresException>(() => db.Database.MigrateAsync(predecessor, ct));
        refused.MessageText.ShouldContain("Cannot discard worker archive evidence");
        (await db.WorkerTaskEnds.SingleAsync(ct)).TaskId.ShouldBe(taskId);
        await db.WorkerTaskEnds.ExecuteDeleteAsync(ct);
        await db.Database.MigrateAsync(predecessor, ct);
        (await db.Agents.Select(a => a.Slug).SingleAsync(ct)).ShouldBe(worker.Slug);
    }
}
