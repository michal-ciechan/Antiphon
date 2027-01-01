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
        var profile = Environment.GetEnvironmentVariable("ANTIPHON_SLOT_QUERY_PROFILE") == "1";
        var copies = profile ? 50_999 : 3_999;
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
        // Bound each profile insert to one event per task. Seed the small run in one statement.
        var batch = profile ? 1 : 20;
        for (var start = 1; start <= 20; start += batch)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "At", "Type", "Detail", "IsLandTerminal")
                SELECT gen_random_uuid(), "Id", "CreatedAt" + i * interval '1 second', i % 14, repeat('history ', 20), false
                FROM "AgentTasks" CROSS JOIN generate_series({start}, {start + batch - 1}) i;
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

    private enum Case
    {
        LeaseMismatch, Stuck, Exhausted, MultipleLegacyBindings, Recorded, LegacyStuck,
        Unbound, Requeued, MultipleBindings, Retry, LegacyRetry, Legacy,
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
        var cases = Enum.GetValues<Case>();
        Case[] excluded = [Case.LeaseMismatch, Case.Stuck, Case.Exhausted, Case.MultipleLegacyBindings, Case.Recorded, Case.LegacyStuck];
        for (var i = 1; i <= 240; i++)
        {
            var cycle = i <= 60 ? excluded : cases;
            var kind = cycle[(i - 1) % cycle.Length];
            var unbound = kind == Case.Unbound;
            var requeued = kind == Case.Requeued;
            var task = Phase9Rows.Task(At);
            task.Id = task.RootTaskId = new Guid(i, 0, 0, new byte[8]);
            task.CompletedAt = At.AddMinutes(i);
            task.RemoteWorkspaceSlotId = $"ws-{i % 8}";
            task.RemoteWorkspaceSlotGeneration = unbound ? null : i;
            task.Attempt = 2;
            task.RunnerId = requeued ? null : "runner";
            if (requeued) task.Status = AgentTaskStatus.Queued;
            db.Add(task);

            var runner = task.RunnerId ?? "desktop";
            var attempt = $"slot {task.RemoteWorkspaceSlotId} generation {task.RemoteWorkspaceSlotGeneration ?? 0} task attempt ";
            var preparation = new Guid(i, 1, 0, new byte[8]);
            var leaseId = new Guid(i, 2, 0, new byte[8]);
            var boundAttempt = requeued ? 1 : 2;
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

            var leased = kind is Case.LeaseMismatch or Case.Stuck or Case.Exhausted
                or Case.Requeued or Case.MultipleBindings or Case.Retry;
            if (!unbound) Bind(preparation);
            if (kind is Case.MultipleLegacyBindings or Case.MultipleBindings) Bind(Guid.NewGuid());
            if (leased)
            {
                var previous = Guid.NewGuid();
                Event(AgentTaskEventType.WorkspaceSlotLeased, detail, previous, At);
                Warn($"workspace_slot_release_stuck: {detail} lease {previous} was refused after 3 attempts");
                Event(AgentTaskEventType.WorkspaceSlotLeased, kind == Case.LeaseMismatch ? detail + " mismatched" : detail,
                    leaseId, At.AddSeconds(1));
            }
            if (kind == Case.Stuck) Warn($"workspace_slot_release_stuck: {key}was refused after 3 attempts");
            if (kind == Case.Recorded) Warn($"workspace_slot_release_recorded: {detail} recorded released");
            if (kind == Case.LegacyStuck) Warn($"workspace_slot_release_stuck: {attempt}2 is unknown to runner '{runner}' now");
            var refusals = kind switch { Case.Exhausted => 3, Case.Retry or Case.LegacyRetry => 2, _ => 0 };
            for (var n = 0; n < refusals; n++)
                Warn(leased ? $"workspace_slot_release_unknown: {key}was refused as slot_unknown"
                    : $"workspace_slot_release_unknown: {attempt}2 was refused as slot_unknown by runner '{runner}' now");

            var unclear = kind is Case.LeaseMismatch or Case.MultipleLegacyBindings or Case.Recorded;
            if (!excluded.Contains(kind)) owed.Add(task.Id);
            if (unclear) ambiguous.Add(task.Id);
            if (i > 60 && i <= 60 + cases.Length)
            {
                var legacy = unbound ? $"{attempt}2 on runner '{runner}' preparation legacy " : detail + " ";
                histories.Add((task, unclear ? null : new SlotReleaseHistory(leased ? key : legacy,
                    refusals, kind is Case.Stuck or Case.LegacyStuck, unbound ? null : "store", unbound ? null : preparation, leased)));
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
