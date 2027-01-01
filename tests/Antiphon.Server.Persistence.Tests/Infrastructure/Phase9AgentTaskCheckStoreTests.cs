using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskCheckStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Snapshot_claim_settlement_completion_note_and_blocked_reads_filter_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var parentSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var runSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        db.AgentSessions.AddRange(parentSession, runSession);
        var parent = parentSession.Id;
        var checkedTask = Phase9Rows.Task(Now, status: AgentTaskStatus.Working);
        checkedTask.ParentSessionId = parent;
        checkedTask.ReplyTo = AgentTaskReplyTo.Session;
        checkedTask.CheckCount = 2;
        var stamped = Phase9Rows.Task(Now);
        stamped.RootTaskId = checkedTask.Id;
        stamped.ParentSessionId = parent;
        stamped.CompletionNoteQueuedAt = Now;
        var blocked = Phase9Rows.Task(Now, role: AgentTaskRole.Check, status: AgentTaskStatus.Blocked);
        blocked.Result = "reading";
        var blockedEmpty = Phase9Rows.Task(Now, role: AgentTaskRole.Check, status: AgentTaskStatus.Blocked);
        blockedEmpty.Result = "";
        var run = Phase9Rows.Task(Now, sessionId: runSession.Id, role: AgentTaskRole.Check);
        db.AgentTasks.AddRange(checkedTask, stamped, blocked, blockedEmpty, run);
        var queueRoot = Guid.NewGuid();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = parent, Status = QueuedMessageStatus.Sent,
            Origin = QueuedMessageOrigin.Delegation, ConversationKey = $"task:{queueRoot:N}", Body = "done", CreatedAt = Now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskCheckStore(db);

        (await store.FindTaskAsync(checkedTask.Id, default)).ShouldNotBeNull().CheckCount.ShouldBe(2);
        (await store.FindRunSessionAsync(run.Id, default)).ShouldBe(run.AgentSessionId);
        (await store.FindSettlementAsync(stamped.Id, default)).ShouldBe(
            new Antiphon.Server.Application.Interfaces.AgentTaskCheckSettlementRow(AgentTaskStatus.Succeeded, stamped.CompletedAt));
        (await store.FindSettlementAsync(Guid.NewGuid(), default)).ShouldBeNull();

        // The claim: a stale view (another check count) writes nothing and reads nothing back.
        var stale = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == checkedTask.Id);
        stale.CheckCount = 1;
        (await store.TryWriteFactsSnapshotAsync(stale, null, "{}", default)).ShouldBe(0);
        (await store.ReadFactsSnapshotAsync(stale, default)).ShouldBeNull();
        var current = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == checkedTask.Id);
        (await store.TryWriteFactsSnapshotAsync(current, "other", "{}", default)).ShouldBe(0);
        (await store.TryWriteFactsSnapshotAsync(current, null, "{\"a\":1}", default)).ShouldBe(1);
        (await store.ReadFactsSnapshotAsync(current, default)).ShouldBe("{\"a\":1}");

        (await store.HasCompletionNoteAsync(parent, checkedTask.Id, default)).ShouldBeTrue("the stamp on a root task");
        (await store.HasCompletionNoteAsync(parent, queueRoot, default)).ShouldBeTrue("a live Delegation queue row");
        (await store.HasCompletionNoteAsync(Guid.NewGuid(), checkedTask.Id, default)).ShouldBeFalse();
        (await store.HasCompletionNoteAsync(parent, Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.FindCheckOwnerAsync(default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var rows = await store.ListBlockedInterpretationsAsync(default);
        rows.Select(r => r.Id).ShouldBe([blocked.Id]);
        db.Entry(rows[0]).State.ShouldBe(EntityState.Unchanged);
    }

    [Test]
    public async Task C1987_completion_budget()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var writer = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cases = SeedCases(writer);
        await writer.SaveChangesAsync();

        // Model the three short-circuit reads on the actual seed rows, independently of EF.
        var tasks = writer.AgentTasks.Local.ToDictionary(t => t.Id);
        var notes = writer.AgentTaskLandNotifications.Local.ToDictionary(n => n.Id);
        var addressed = notes.Values.ToLookup(n => n.ParentSessionId);
        var queued = writer.SessionQueuedMessages.Local.ToLookup(m => m.AgentSessionId);
        var siblings = tasks.Values.ToLookup(t => t.RootTaskId);

        (string Branch, int Cost) Legacy(Case c)
        {
            foreach (var note in addressed[c.Parent])
                if (note.Kind == LandNotificationKind.TaskCompletion
                    && tasks.TryGetValue(note.TaskId, out var task) && task.RootTaskId == c.Root)
                    return ("N", 1);

            var key = $"task:{c.Root:N}";
            foreach (var row in queued[c.Parent])
                if (row.Origin == QueuedMessageOrigin.Delegation && row.Status != QueuedMessageStatus.Canceled
                    && string.Equals(row.ConversationKey, key, StringComparison.Ordinal)
                    && (row.SourceLandNotificationId is not Guid source
                        || notes.TryGetValue(source, out var linked) && linked.Kind == LandNotificationKind.TaskCompletion))
                    return ("Q", 2);

            return siblings[c.Root].Any(t => t.ParentSessionId == c.Parent && t.CompletionNoteQueuedAt.HasValue)
                ? ("S", 3) : ("miss", 3);
        }

        await using var reader = new CompletionReader(schema.ConnectionString);
        var expected = cases.Select(Legacy).ToArray();
        foreach (var c in cases)
            await reader.ReadAsync(c.Name, c.Parent, c.Root);

        reader.Report("budget");
        Console.WriteLine("legacy " + string.Join(" ", cases.Zip(expected, (c, e) => $"{c.Name}={e.Branch}/{e.Cost}")));
        cases.Count.ShouldBe(32);
        for (var i = 0; i < cases.Count; i++)
        {
            var label = $"{cases[i].Name} first branch {expected[i].Branch}";
            expected[i].Branch.ShouldBe(cases[i].Expected, label);
            reader.Reads[i].Answer.ShouldBe(expected[i].Branch != "miss", label);
        }
        reader.AssertBudget("budget-counts");
    }

    [Test]
    public async Task Settled_tasks_with_a_completion_note_are_the_ones_the_single_question_names()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cases = SeedCases(db);
        var asked = cases.Select(c => (c.Name, Task: AddTask(db, c.Parent, c.Root))).ToList();
        var settled = new[] { AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled };
        for (var i = 0; i < asked.Count; i++)
            asked[i].Task.Status = settled[i % settled.Length];
        var yes = cases.First(c => c.Expected != "miss");
        var open = Enum.GetValues<AgentTaskStatus>().Except(settled).Select(status =>
        {
            var task = AddTask(db, yes.Parent, yes.Root);
            task.Status = status;
            return task;
        }).ToList();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskCheckStore(db);

        var expected = new List<Guid>();
        foreach (var (case_, task) in cases.Zip(asked, (c, a) => (c, a.Task)))
            if (await store.HasCompletionNoteAsync(case_.Parent, case_.Root, default))
                expected.Add(task.Id);
        expected.Count.ShouldBeInRange(1, cases.Count - 1);

        var rows = await store.ListSettledWithCompletionNoteAsync(
            [.. asked.Select(a => a.Task.Id), .. open.Select(t => t.Id), Guid.NewGuid()], default);

        string Names(IEnumerable<Guid> ids) => string.Join(", ", asked.Where(a => ids.Contains(a.Task.Id)).Select(a => a.Name));
        Names(rows.Select(r => r.Id)).ShouldBe(Names(expected));
        rows.Count.ShouldBe(expected.Count, "no open task and no unknown id");
        foreach (var row in rows)
            (row.Status, row.CompletedAt).ShouldBe(asked.Single(a => a.Task.Id == row.Id) is var a
                ? (a.Task.Status, a.Task.CompletedAt) : default);
    }

    [Test]
    public async Task C1987_completion_follows_commits()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var writer = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var parent = AddSession(writer);
        var root = Guid.NewGuid();
        await writer.SaveChangesAsync();
        await using var reader = new CompletionReader(schema.ConnectionString);
        await reader.ReadAsync("absent", parent, root);

        var message = AddMessage(writer, parent, root);
        await writer.SaveChangesAsync();
        await reader.ReadAsync("pending", parent, root);
        message.Status = QueuedMessageStatus.Canceled;
        await writer.SaveChangesAsync();
        await reader.ReadAsync("canceled", parent, root);
        writer.Remove(message);
        AddTask(writer, parent, root).CompletionNoteQueuedAt = Now;
        await writer.SaveChangesAsync();
        await reader.ReadAsync("retained-stamp", parent, root);

        reader.Report("commit");
        reader.Reads.Select(r => r.Answer).ShouldBe([false, true, false, true]);
        await Should.ThrowAsync<OperationCanceledException>(() =>
            reader.Store.HasCompletionNoteAsync(parent, root, new CancellationToken(canceled: true)));
        var fault = new InvalidOperationException("injected completion read failure");
        reader.Fault = fault;
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            reader.Store.HasCompletionNoteAsync(parent, root, default));
        error.ShouldBeSameAs(fault);
        reader.FaultAttempts.ShouldBe(1);
        Console.WriteLine($"commit canceled token propagated, injected failure propagated in {reader.FaultAttempts} attempt");
        reader.AssertBudget("commit-counts");
    }

    [Test]
    public async Task Completion_note_reads_one_conversation_of_a_busy_orchestrator()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var writer = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var parent = AddSession(writer);
        var roots = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var root in roots)
        {
            var task = AddTask(writer, parent, root);
            var source = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Completed, At = Now };
            writer.Add(source);
            writer.Add(new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id, ParentSessionId = parent,
                Kind = LandNotificationKind.TaskCompletion, State = LandNotificationState.Confirmed, Body = "done", CreatedAt = Now, NextAttemptAt = Now,
            });
            AddMessage(writer, parent, root).Status = QueuedMessageStatus.Sent;
        }
        var open = AddTask(writer, parent, Guid.NewGuid()).RootTaskId;
        await writer.SaveChangesAsync();
        await writer.Database.ExecuteSqlRawAsync("ANALYZE");

        await using var reader = new CompletionReader(schema.ConnectionString);
        await reader.ReadAsync("no-note", parent, open);
        reader.Reads.Single().Answer.ShouldBeFalse();

        await writer.Database.OpenConnectionAsync();
        await using var explain = writer.Database.GetDbConnection().CreateCommand();
        explain.CommandText = "EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + reader.Sql;
        foreach (var (name, value) in reader.Parameters)
        {
            var parameter = explain.CreateParameter();
            (parameter.ParameterName, parameter.Value) = (name, value);
            explain.Parameters.Add(parameter);
        }
        var plan = (string)(await explain.ExecuteScalarAsync())!;
        plan.ShouldContain("IX_SessionQueuedMessages_DelegationConversation");
        plan.ShouldContain("IX_AgentTaskLandNotifications_TaskId");
        plan.ShouldNotContain("Seq Scan");
        // Reading the session's 2,000 rows takes more than 80 buffers.
        using var json = JsonDocument.Parse(plan);
        json.RootElement[0].GetProperty("Plan").GetProperty("Shared Hit Blocks").GetInt64().ShouldBeLessThan(40);
    }

    private sealed record Case(string Name, string Expected, Guid Parent, Guid Root);

    private static List<Case> SeedCases(AppDbContext db)
    {
        var cases = new List<Case>();
        Case New(string name, string expected = "miss")
        {
            var c = new Case(name, expected, AddSession(db), Guid.NewGuid());
            cases.Add(c);
            return c;
        }

        AgentTaskLandNotification Note(Guid parent, Guid root, LandNotificationKind kind = LandNotificationKind.TaskCompletion)
        {
            var child = AddTask(db, AddSession(db), root);
            var source = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = child.Id, Type = AgentTaskEventType.Completed, At = Now,
            };
            db.Add(source);
            return db.Add(new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = child.Id, SourceEventId = source.Id, ParentSessionId = parent,
                Kind = kind, State = LandNotificationState.Canceled, Body = "done", CreatedAt = Now, NextAttemptAt = Now,
            }).Entity;
        }

        foreach (var mask in new[] { "100", "010", "001", "000", "110", "101", "011", "111" })
        {
            var c = New(mask, mask[0] == '1' ? "N" : mask[1] == '1' ? "Q" : mask[2] == '1' ? "S" : "miss");
            if (mask[0] == '1') Note(c.Parent, c.Root);
            if (mask[1] == '1') AddMessage(db, c.Parent, c.Root);
            if (mask[2] == '1') AddTask(db, c.Parent, c.Root).CompletionNoteQueuedAt = Now;
        }
        foreach (var state in Enum.GetValues<LandNotificationState>())
        {
            if (state == LandNotificationState.Canceled) continue;
            var c = New($"N-{state}", "N");
            Note(c.Parent, c.Root).State = state;
        }

        var unstamped = New("S-null");
        AddTask(db, unstamped.Parent, unstamped.Root);
        AddTask(db, AddSession(db), New("S-parent").Root).CompletionNoteQueuedAt = Now;
        AddTask(db, New("S-root").Parent, Guid.NewGuid()).CompletionNoteQueuedAt = Now;

        var outcome = New("N-kind");
        Note(outcome.Parent, outcome.Root, LandNotificationKind.Outcome);
        Note(AddSession(db), New("N-parent").Root);
        Note(New("N-root").Parent, Guid.NewGuid());
        var cross = New("N-cross");
        Note(cross.Parent, Guid.NewGuid());
        AddTask(db, cross.Parent, cross.Root);

        SessionQueuedMessage Queue(string name, string expected = "miss")
        {
            var c = New(name, expected);
            return AddMessage(db, c.Parent, c.Root);
        }

        Queue("Q-sent", "Q").Status = QueuedMessageStatus.Sent;
        Queue("Q-linked", "Q").SourceLandNotificationId = Note(AddSession(db), Guid.NewGuid()).Id;
        Queue("Q-session").AgentSessionId = AddSession(db);
        Queue("Q-origin").Origin = QueuedMessageOrigin.Check;
        Queue("Q-suffix").ConversationKey += "x";
        Queue("Q-root").ConversationKey = $"task:{Guid.NewGuid():N}";
        Queue("Q-null").ConversationKey = null;
        Queue("Q-canceled").Status = QueuedMessageStatus.Canceled;
        Queue("Q-dangling").SourceLandNotificationId = Guid.NewGuid();
        Queue("Q-kind").SourceLandNotificationId = Note(AddSession(db), Guid.NewGuid(), LandNotificationKind.Outcome).Id;
        return cases;
    }

    private static Guid AddSession(AppDbContext db) =>
        db.Add(Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now)).Entity.Id;

    private static AgentTask AddTask(AppDbContext db, Guid parent, Guid root)
    {
        var task = Phase9Rows.Task(Now);
        task.ParentSessionId = parent;
        task.RootTaskId = root;
        return db.Add(task).Entity;
    }

    private static SessionQueuedMessage AddMessage(AppDbContext db, Guid parent, Guid root) =>
        db.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = parent, Sequence = 1, Body = "done", CreatedAt = Now,
            Origin = QueuedMessageOrigin.Delegation, ConversationKey = $"task:{root:N}", Status = QueuedMessageStatus.Pending,
        }).Entity;

    private sealed record Observation(string Name, bool Answer, long Total, long Tagged, long Untagged,
        (long Begin, long Commit, long Rollback, long Savepoint, long Release) Transactions, int Tracked, bool SingleRead);

    private sealed class CompletionReader : DbCommandInterceptor, IAsyncDisposable
    {
        private const string Tag = "rt.check.completion-note";
        private readonly DbCommandMetrics _commands = new();
        private readonly DbCallSiteMetrics _sites = new();
        private readonly AppDbContext _db;
        private bool _singleRead;
        public AgentTaskCheckStore Store { get; }
        public List<Observation> Reads { get; } = [];
        public InvalidOperationException? Fault { get; set; }
        public int FaultAttempts { get; private set; }
        public string? Sql { get; private set; }
        public List<(string Name, object? Value)> Parameters { get; private set; } = [];

        public CompletionReader(string connectionString)
        {
            _db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString, _commands, _sites.Transactions, this));
            Store = new AgentTaskCheckStore(_db);
        }

        public async Task ReadAsync(string name, Guid parent, Guid root)
        {
            _singleRead = false;
            var before = _commands.Read();
            var start = _sites.Read();
            var answer = await Store.HasCompletionNoteAsync(parent, root, default);
            var after = _commands.Read();
            var end = _sites.Read();
            Reads.Add(new(name, answer, after.Total - before.Total,
                after.Tags.GetValueOrDefault(Tag) - before.Tags.GetValueOrDefault(Tag), after.Untagged - before.Untagged,
                (end.Begin - start.Begin, end.Commit - start.Commit, end.Rollback - start.Rollback,
                    end.Savepoint - start.Savepoint, end.Release - start.Release),
                _db.ChangeTracker.Entries().Count(), _singleRead));
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Fault is null) return ValueTask.FromResult(result);
            FaultAttempts++;
            throw Fault;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText.TrimEnd();
            if (sql.EndsWith(';')) sql = sql[..^1];
            Sql = sql;
            Parameters = [.. command.Parameters.Cast<DbParameter>().Select(p => (p.ParameterName, p.Value))];
            if (Reads.Count == 0) Console.WriteLine(sql); // Generated fixture SQL, no parameter values.
            _singleRead = !sql.Contains(';') && command.Parameters.Count > 0
                && sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("AgentTaskLandNotifications") && sql.Contains("SessionQueuedMessages")
                && sql.Contains("AgentTasks") && result.FieldCount == 1 && result.GetFieldType(0) == typeof(bool);
            return ValueTask.FromResult(result);
        }

        public void Report(string label)
        {
            Console.WriteLine($"{label} counts [{string.Join(",", Reads.Take(4).Select(r => r.Total))}]");
            foreach (var r in Reads) Console.WriteLine($"{label} {r}");
        }

        public void AssertBudget(string label)
        {
            Reads.Take(4).Select(r => r.Total).ShouldBe([1L, 1L, 1L, 1L], label);
            foreach (var r in Reads.Skip(4)) r.Total.ShouldBe(1, r.Name);
            foreach (var r in Reads)
            {
                r.Tagged.ShouldBe(1, r.Name);
                r.Untagged.ShouldBe(0, r.Name);
                r.Transactions.ShouldBe((0L, 0L, 0L, 0L, 0L), r.Name);
                r.Tracked.ShouldBe(0, r.Name);
                r.SingleRead.ShouldBeTrue(r.Name);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _db.DisposeAsync();
            _commands.Dispose();
        }
    }
}
