using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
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
        // Use the full desktop profile on demand. The smaller fixture still has more
        // than 2,000 event pages, so a global history scan fails the same bound.
        var copies = Environment.GetEnvironmentVariable("ANTIPHON_SLOT_QUERY_PROFILE") == "1" ? 50999 : 3999;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentSessions"
            SELECT c.* FROM "AgentSessions" s CROSS JOIN generate_series(1, {copies}) i
            CROSS JOIN LATERAL jsonb_populate_record(s, jsonb_build_object('Id', md5('session' || i)::uuid)) c;
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTasks"
            SELECT c.* FROM "AgentTasks" t CROSS JOIN generate_series(1, {copies}) i
            CROSS JOIN LATERAL jsonb_populate_record(t, jsonb_build_object(
                'Id', md5('task' || i)::uuid, 'RootTaskId', md5('task' || i)::uuid,
                'AgentSessionId', md5('session' || i)::uuid, 'CompletedAt', t."CompletedAt" - i * interval '1 minute',
                'RemoteWorkspaceSlotId', CASE WHEN i <= 13 OR i % 3 = 0 THEN 'ws-' || i % 40 END,
                'RemoteWorkspaceSlotGeneration', 2000 - i / 40,
                'RemoteWorkspaceSlotReleasedAt', CASE WHEN i > 13 AND i % 3 = 0 THEN t."CompletedAt" END)) c;
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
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
        for (var i = 1; i <= 20; i++)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "At", "Type", "Detail", "IsLandTerminal")
                SELECT gen_random_uuid(), "Id", "CreatedAt" + {i} * interval '1 second', {i % 14}, repeat('history ', 20), false
                FROM "AgentTasks";
                """);
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "AgentTasks", "AgentTaskEvents", "TaskWorktreeMirrorBindings";""");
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
        Console.WriteLine($"Owed tasks={copies + 1} blocks={blocks}, ms={json.RootElement[0].GetProperty("Execution Time")}");
        PrintPlan(root);
        plan.ShouldContain(HotProbeIndexes.UnreleasedSlotName);
        // A whole-history pass over unrelated tasks costs thousands of buffers.
        blocks.ShouldBeLessThan(2000);
    }

    [Test]
    public async Task Lease_and_legacy_decisions_precede_paging_even_when_the_first_fifty_are_excluded()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = schema.CreateDbContext();
        var owed = new List<Guid>();
        var ambiguous = new List<Guid>();
        var histories = new List<(AgentTask Task, SlotReleaseHistory? Expected)>();

        // The first sixty are ambiguous, stuck or out of retries. Then interleave them
        // with more than a page of good leases, including direct slots retained after requeue.
        for (var i = 1; i <= 240; i++)
        {
            var kind = (i - 1) % (i <= 60 ? 6 : 12);
            var task = Phase9Rows.Task(At);
            task.Id = task.RootTaskId = new Guid(i, 0, 0, new byte[8]);
            task.CompletedAt = At.AddMinutes(i);
            task.RemoteWorkspaceSlotId = $"ws-{i % 8}";
            task.RemoteWorkspaceSlotGeneration = kind == 6 ? null : i;
            task.Attempt = 2;
            task.RunnerId = kind == 7 ? null : "runner";
            if (kind == 7) task.Status = AgentTaskStatus.Queued;
            db.Add(task);

            var runner = task.RunnerId ?? "desktop";
            var attempt = $"slot {task.RemoteWorkspaceSlotId} generation {task.RemoteWorkspaceSlotGeneration ?? 0} task attempt ";
            var preparation = new Guid(i, 1, 0, new byte[8]);
            var leaseId = new Guid(i, 2, 0, new byte[8]);
            var boundAttempt = kind == 7 ? 1 : 2;
            var detail = $"{attempt}{boundAttempt} on runner '{runner}' preparation {preparation}";
            var key = $"{detail} lease {leaseId} ";
            void Bind(Guid id) => db.Add(new TaskWorktreeMirrorBinding
            {
                Id = Guid.NewGuid(), TaskId = task.Id, RunnerId = runner, Attempt = boundAttempt,
                RunnerStoreId = "store", PreparationId = id, BindingId = Guid.NewGuid(), CreatedAt = At,
            });
            void Event(AgentTaskEventType type, string text, Guid id, DateTime at) => db.Add(new AgentTaskEvent
            {
                Id = id, AgentTaskId = task.Id, Type = type, At = at, Detail = text,
            });
            void Warn(string text) => Event(AgentTaskEventType.Warning, text, Guid.NewGuid(), At.AddSeconds(5));

            var leased = kind is 0 or 1 or 2 or 7 or 8 or 9;
            if (kind != 6) Bind(preparation);
            if (kind is 3 or 8) Bind(Guid.NewGuid());
            if (leased)
            {
                var previous = Guid.NewGuid();
                Event(AgentTaskEventType.WorkspaceSlotLeased, detail, previous, At);
                Warn($"workspace_slot_release_stuck: {detail} lease {previous} was refused after 3 attempts");
                Event(AgentTaskEventType.WorkspaceSlotLeased, kind == 0 ? detail + " mismatched" : detail, leaseId, At.AddSeconds(1));
            }
            if (kind == 1) Warn($"workspace_slot_release_stuck: {key}was refused after 3 attempts");
            if (kind == 4) Warn($"workspace_slot_release_recorded: {detail} recorded released");
            if (kind == 5) Warn($"workspace_slot_release_stuck: {attempt}2 is unknown to runner '{runner}' now");
            var refusals = kind switch { 2 => 3, 9 or 10 => 2, _ => 0 };
            for (var n = 0; n < refusals; n++)
                Warn(leased ? $"workspace_slot_release_unknown: {key}was refused as slot_unknown"
                    : $"workspace_slot_release_unknown: {attempt}2 was refused as slot_unknown by runner '{runner}' now");

            if (kind >= 6) owed.Add(task.Id);
            if (kind is 0 or 3 or 4) ambiguous.Add(task.Id);
            if (i is > 60 and <= 72)
            {
                var legacy = kind == 6 ? $"{attempt}2 on runner '{runner}' preparation legacy " : detail + " ";
                histories.Add((task, kind is 0 or 3 or 4 ? null : new SlotReleaseHistory(leased ? key : legacy,
                    refusals, kind is 1 or 5, kind == 6 ? null : "store", kind == 6 ? null : preparation, leased)));
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new WorkspaceSlotReleaseStore(db);
        (await store.ListOwedAsync(default)).Select(t => t.Id).ShouldBe(owed.Take(50));
        (await store.ListAmbiguousAsync(default)).Select(t => t.TaskId).Order().ShouldBe(ambiguous.Order());
        foreach (var (task, expected) in histories)
            (await store.ReadHistoryAsync(task, default)).ShouldBe(expected, $"task {task.Id}");
    }

    private static void PrintPlan(JsonElement node, string indent = "")
    {
        node.TryGetProperty("Relation Name", out var relation);
        node.TryGetProperty("Index Name", out var index);
        Console.WriteLine($"{indent}{node.GetProperty("Node Type")} {relation} {index} rows={node.GetProperty("Actual Rows")} est={node.GetProperty("Plan Rows")} " +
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
