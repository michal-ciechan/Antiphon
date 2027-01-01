using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class WorkspaceSlotReleaseQueryTests
{
    private static readonly DateTime At = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Owed_probes_lease_history_only_for_unreleased_slots()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new Capture();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, capture));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        var task = Phase9Rows.Task(At, session.Id);
        task.Goal = new string('g', 1024);
        task.RunnerId = "runner";
        task.Attempt = 1;
        db.AddRange(session, task);
        await db.SaveChangesAsync();

        // Clone the two templates in Postgres. Reuse slot names across generations, with
        // 13 still occupied, a much larger released population and non-slot tasks.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentSessions"
            SELECT c.* FROM "AgentSessions" s CROSS JOIN generate_series(1, 50999) i
            CROSS JOIN LATERAL jsonb_populate_record(s, jsonb_build_object('Id', md5('session' || i)::uuid)) c;

            INSERT INTO "AgentTasks"
            SELECT c.* FROM "AgentTasks" t CROSS JOIN generate_series(1, 50999) i
            CROSS JOIN LATERAL jsonb_populate_record(t, jsonb_build_object(
                'Id', md5('task' || i)::uuid, 'RootTaskId', md5('task' || i)::uuid,
                'AgentSessionId', md5('session' || i)::uuid, 'CompletedAt', t."CompletedAt" - i * interval '1 minute',
                'RemoteWorkspaceSlotId', CASE WHEN i <= 13 OR i % 3 = 0 THEN 'ws-' || i % 40 END,
                'RemoteWorkspaceSlotGeneration', 2000 - i / 40,
                'RemoteWorkspaceSlotReleasedAt', CASE WHEN i > 13 AND i % 3 = 0 THEN t."CompletedAt" END)) c;

            INSERT INTO "TaskWorktreeMirrorBindings" ("Id", "TaskId", "Attempt", "RunnerId", "RunnerStoreId",
                "PreparationId", "BindingId", "CommonDirectory", "GitDirectory", "WorktreePath", "SourceFullRef",
                "RepositoryIdentity", "CreationBaselineSha", "CreatedAt")
            SELECT gen_random_uuid(), "Id", 1, 'runner', 'store', gen_random_uuid(), gen_random_uuid(),
                '/repo', '/git', '/work/' || "RemoteWorkspaceSlotId", 'refs/heads/test', 'repo', repeat('a', 40), "CreatedAt"
            FROM "AgentTasks" WHERE "RemoteWorkspaceSlotId" IS NOT NULL;

            INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "At", "Type", "Detail", "IsLandTerminal")
            SELECT gen_random_uuid(), t."Id", t."CreatedAt", {(int)AgentTaskEventType.WorkspaceSlotLeased},
                'slot ' || t."RemoteWorkspaceSlotId" || ' generation ' || t."RemoteWorkspaceSlotGeneration"
                || ' task attempt 1 on runner ''runner'' preparation ' || b."PreparationId", false
            FROM "AgentTasks" t JOIN "TaskWorktreeMirrorBindings" b ON b."TaskId" = t."Id";
            """);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "At", "Type", "Detail", "IsLandTerminal")
            SELECT gen_random_uuid(), "Id", "CreatedAt" + i * interval '1 second', i % 14, repeat('history ', 20), false
            FROM "AgentTasks" CROSS JOIN generate_series(1, 20) i;
            ANALYZE "AgentTasks", "AgentTaskEvents", "TaskWorktreeMirrorBindings";
            """);
        db.ChangeTracker.Clear();
        capture.Commands.Clear();

        var owed = await new WorkspaceSlotReleaseStore(db).ListOwedAsync(default);
        owed.Count.ShouldBe(13);
        var (sql, parameters) = capture.Commands.First();
        await using var connection = new NpgsqlConnection(schema.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, connection);
        explain.Parameters.AddRange(parameters);
        var plan = (string)(await explain.ExecuteScalarAsync())!;
        using var json = JsonDocument.Parse(plan);
        var root = json.RootElement[0].GetProperty("Plan");
        var blocks = root.GetProperty("Shared Hit Blocks").GetInt64() + root.GetProperty("Shared Read Blocks").GetInt64();
        Console.WriteLine($"Owed blocks={blocks}, ms={json.RootElement[0].GetProperty("Execution Time")}");
        PrintPlan(root);
        plan.ShouldContain(HotProbeIndexes.UnreleasedSlotName);
        // A whole-history pass over unrelated tasks costs thousands of buffers.
        blocks.ShouldBeLessThan(2000);
    }

    private static void PrintPlan(JsonElement node, string indent = "")
    {
        node.TryGetProperty("Relation Name", out var relation);
        node.TryGetProperty("Index Name", out var index);
        Console.WriteLine($"{indent}{node.GetProperty("Node Type")} {relation} {index} rows={node.GetProperty("Actual Rows")} " +
            $"loops={node.GetProperty("Actual Loops")} ms={node.GetProperty("Actual Total Time")} " +
            $"hit={node.GetProperty("Shared Hit Blocks")} read={node.GetProperty("Shared Read Blocks")}");
        if (node.TryGetProperty("Plans", out var children))
            foreach (var child in children.EnumerateArray()) PrintPlan(child, indent + "  ");
    }

    private sealed class Capture : DbCommandInterceptor
    {
        public List<(string Sql, NpgsqlParameter[] Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray()));
            return ValueTask.FromResult(result);
        }
    }
}
