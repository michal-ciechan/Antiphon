using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Services;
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

/// <summary>The census of evidence owners feeds a sweep that deletes, so a task that is not eligible must never be in it.</summary>
[Category("Integration")]
public sealed class RetentionEvidenceOwnerQueryTests
{
    private static readonly DateTime Cutoff = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly AgentTaskStatus[] Terminal = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];
    private static readonly SessionStatus[] Live = [SessionStatus.Created, SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    /// <summary>One change to an eligible task, and whether the task stays eligible.</summary>
    private sealed record Change(string Name, bool Eligible, Action<AgentTask, List<object>> Apply);

    [Test]
    public async Task Census_equals_the_rule_and_the_former_query_on_mixed_tasks()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var sessions = Enum.GetValues<SessionStatus>().ToDictionary(s => s, s => Phase9Rows.Session(AgentKind.ClaudeCode, s, Cutoff));
        var changes = Changes(sessions);
        var random = new Random(20261226);
        var tasks = new List<(AgentTask Task, string Name, bool Eligible)>();
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.AddRange(sessions.Values);
            await seed.SaveChangesAsync();
            void Add(params Change[] applied)
            {
                var task = EligibleTask();
                var extra = new List<object>();
                foreach (var change in applied) change.Apply(task, extra);
                seed.AgentTasks.Add(task);
                seed.AddRange(extra);
                tasks.Add((task, string.Join(" + ", applied.Select(c => c.Name)), applied.All(c => c.Eligible)));
            }

            Add();
            foreach (var change in changes) Add(change);
            // Changes of different kinds together; the part of the name before ':' is the kind.
            var kinds = changes.GroupBy(c => c.Name.Split(':')[0]).Select(g => g.ToArray()).ToArray();
            for (var i = 0; i < 600; i++)
                Add(kinds.Where(_ => random.Next(3) == 0).Select(kind =>
                {
                    var allowed = kind.Where(c => c.Eligible).ToArray();
                    return allowed.Length > 0 && random.Next(4) != 0 ? allowed[random.Next(allowed.Length)] : kind[random.Next(kind.Length)];
                }).ToArray());
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new RunnerWorktreeRetentionStore(db);
        var actual = await store.ListEvidenceOwnersAsync("server2", Cutoff, default);

        var names = tasks.ToDictionary(t => t.Task.Id, t => t.Name);
        var expected = tasks.Where(t => t.Eligible).Select(t => t.Task.Id).ToHashSet();
        expected.Count.ShouldBeInRange(50, tasks.Count - 200, "both answers are well represented");
        actual.Where(o => !expected.Contains(o.Id)).Select(o => names[o.Id]).ShouldBeEmpty("listed but not eligible");
        expected.Except(actual.Select(o => o.Id)).Select(id => names[id]).ShouldBeEmpty("eligible but not listed");
        var former = await FormerQuery(db, "server2", Cutoff).OrderBy(t => t.Id).Select(t => new { t.Id, t.ConcurrencyToken }).ToListAsync();
        actual.ShouldBe(former.Select(t => (t.Id, t.ConcurrencyToken)), "same rows, order and tokens as the former query");

        // The checks right before a deletion use the same condition.
        foreach (var (task, name, eligible) in tasks.Take(changes.Count + 60))
        {
            (await store.IsEvidenceOwnerAsync("server2", Cutoff, task.Id, default)).ShouldBe(eligible, name);
            (await store.FindEvidenceOwnerTokenAsync("server2", Cutoff, task.Id, default))
                .ShouldBe(eligible ? task.ConcurrencyToken : null, name);
        }
    }

    [Test]
    public async Task Census_reads_the_events_once_not_once_per_live_session()
    {
        const int owners = 3000, perTask = 4, live = 25;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new Capture();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(schema.ConnectionString))
            .AddInterceptors(capture).Options;
        await using var db = new AppDbContext(options);
        var ended = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Cutoff);
        db.AgentSessions.Add(ended);
        db.AgentSessions.AddRange(Enumerable.Range(0, live).Select(_ => Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Cutoff)));
        for (var i = 0; i < owners; i++)
        {
            var task = EligibleTask();
            db.AgentTasks.Add(task);
            for (var e = 0; e < perTask; e++) db.AgentTaskEvents.Add(Event(task.Id, ended.Id));
        }
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ANALYZE");

        capture.Commands.Clear();
        var store = new RunnerWorktreeRetentionStore(db);
        (await store.ListEvidenceOwnersAsync("server2", Cutoff, default)).Count.ShouldBe(owners);
        var census = capture.Commands.ShouldHaveSingleItem();

        capture.Commands.Clear();
        (await FormerQuery(db, "server2", Cutoff).OrderBy(t => t.Id).Select(t => new { t.Id, t.ConcurrencyToken }).ToListAsync()).Count.ShouldBe(owners);
        var former = capture.Commands.ShouldHaveSingleItem();

        const long events = owners * perTask;
        (await EventRowsReadAsync(schema.ConnectionString, census)).ShouldBeInRange(1, events * 2);
        (await EventRowsReadAsync(schema.ConnectionString, former)).ShouldBeGreaterThan(events * 10, "the fixture shows the former cost");
    }

    private static List<Change> Changes(Dictionary<SessionStatus, AgentSession> sessions)
    {
        var changes = new List<Change>
        {
            new("runner: other", false, (t, _) => t.RunnerId = "server2-temp"),
            new("runner: none", false, (t, _) => t.RunnerId = null),
            new("completed: at cutoff", true, (t, _) => t.CompletedAt = Cutoff),
            new("completed: later", false, (t, _) => t.CompletedAt = Cutoff.AddSeconds(1)),
            new("completed: never", false, (t, _) => t.CompletedAt = null),
            new("slot: held", false, (t, _) => t.RemoteWorkspaceSlotId = "slot-1"),
            new("slot: released", true, (t, _) => (t.RemoteWorkspaceSlotId, t.RemoteWorkspaceSlotReleasedAt) = ("slot-1", Cutoff)),
            new("result: only a file", false, (t, _) => (t.Result, t.ResultFilePath) = (null, "/tmp/report.md")),
            new("result: text and file", true, (t, _) => t.ResultFilePath = "/tmp/report.md"),
            new("result: none", true, (t, _) => t.Result = null),
            new("land time: requested", false, (t, _) => t.LandRequestedAt = Cutoff),
            new("land time: started", false, (t, _) => t.LandStartedAt = Cutoff),
            new("land: pending", false, (t, rows) => rows.Add(Land(t.Id, true))),
            new("land: finished", true, (t, rows) => rows.Add(Land(t.Id, false))),
            new("debt: ready, confirmed", true, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Ready, "aaa", "aaa"))),
            new("debt: ready, confirmation differs", false, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Ready, "aaa", "bbb"))),
            new("debt: ready, not confirmed", false, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Ready, "aaa", null))),
            new("debt: ready, no source", false, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Ready, null, null))),
            new("debt: ready, blank source", false, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Ready, " \t", " \t"))),
            new("debt: superseded", true, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Superseded, "aaa", null))),
            new("debt: abandoned", true, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Abandoned, null, null))),
            new("debt: pending", false, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Pending, "aaa", "aaa"))),
            new("debt: held", false, (t, rows) => rows.Add(Debt(t.Id, AgentTaskSyncDebtState.Held, "aaa", "aaa"))),
            new("event: no session", true, (t, rows) => rows.Add(Event(t.Id, null))),
            new("event: unknown session", true, (t, rows) => rows.Add(Event(t.Id, Guid.NewGuid()))),
        };
        foreach (var status in Enum.GetValues<AgentTaskStatus>())
            changes.Add(new($"status: {status}", Terminal.Contains(status), (t, _) => t.Status = status));
        foreach (var (status, session) in sessions)
        {
            var ended = !Live.Contains(status);
            changes.Add(new($"session: {status}", ended, (t, _) => t.AgentSessionId = session.Id));
            changes.Add(new($"event: {status} between others", ended, (t, rows) => rows.AddRange(
                [Event(t.Id, null), Event(t.Id, session.Id), Event(t.Id, sessions[SessionStatus.Stopped].Id)])));
        }
        return changes;
    }

    private static IQueryable<AgentTask> FormerQuery(AppDbContext db, string runnerId, DateTime cutoff) =>
        db.AgentTasks.AsNoTracking().Where(task => task.RunnerId == runnerId
            && Terminal.Contains(task.Status) && task.CompletedAt <= cutoff
            && (task.RemoteWorkspaceSlotId == null || task.RemoteWorkspaceSlotReleasedAt != null)
            && (task.Result != null || task.ResultFilePath == null)
            && task.LandRequestedAt == null && task.LandStartedAt == null
            && !db.AgentTaskLandRequests.Any(land => land.TaskId == task.Id && land.IsPending)
            && !db.AgentTaskSyncDebts.Where(SyncDebtRetentionPolicy.Unpaid).Any(debt => debt.TaskId == task.Id)
            && !db.AgentSessions.Any(session => Live.Contains(session.Status)
                && (session.Id == task.AgentSessionId || db.AgentTaskEvents.Any(evt =>
                    evt.AgentTaskId == task.Id && evt.AgentSessionId == session.Id))));

    private static AgentTask EligibleTask()
    {
        var task = Phase9Rows.Task(Cutoff.AddDays(-2));
        (task.RunnerId, task.CompletedAt, task.Result) = ("server2", Cutoff.AddDays(-1), "done");
        return task;
    }

    private static AgentTaskEvent Event(Guid taskId, Guid? sessionId) => new()
    {
        Id = Guid.NewGuid(), AgentTaskId = taskId, AgentSessionId = sessionId, Type = AgentTaskEventType.Warning, At = Cutoff, Detail = "event",
    };

    private static AgentTaskLandRequest Land(Guid taskId, bool pending) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, State = LandRequestState.Queued, IsPending = pending, RequestedAt = Cutoff,
        LastEvaluatedAt = Cutoff, LastProgressAt = Cutoff,
    };

    private static AgentTaskSyncDebt Debt(Guid taskId, AgentTaskSyncDebtState state, string? source, string? confirmed)
    {
        var debt = Phase9Rows.Debt(taskId, state);
        (debt.SourceSha, debt.ConfirmedSha) = (source, confirmed);
        return debt;
    }

    private static async Task<long> EventRowsReadAsync(string connectionString, (string Sql, NpgsqlParameter[] Parameters) command)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        // Production's event table is far larger than work_mem, so PostgreSQL cannot hash all of it for a subquery.
        await using (var small = new NpgsqlCommand("SET work_mem = '64kB'", connection)) await small.ExecuteNonQueryAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + command.Sql, connection);
        explain.Parameters.AddRange(command.Parameters);
        using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync())!);
        return Read(plan.RootElement[0].GetProperty("Plan"));

        static long Read(JsonElement node)
        {
            long Value(string name) => node.TryGetProperty(name, out var value) ? (long)value.GetDouble() : 0;
            var own = node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "AgentTaskEvents"
                ? (Value("Actual Rows") + Value("Rows Removed by Filter")) * Value("Actual Loops") : 0;
            return own + (node.TryGetProperty("Plans", out var children) ? children.EnumerateArray().Sum(Read) : 0);
        }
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
