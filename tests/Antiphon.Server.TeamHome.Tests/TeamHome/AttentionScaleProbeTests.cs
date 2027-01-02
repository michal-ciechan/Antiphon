using Antiphon.Server.Application.Services;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

// CARD-2833. The normal run exercises the same card and caller decisions on a small history.
// Set ANTIPHON_ATTENTION_SCALE=1 for both measurements against one shared, isolated seed.
[Category("Integration")]
[NotInParallel]
[ClassDataSource<TeamHomeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class AttentionScaleProbeTests(TeamHomeApiTests.Factory factory)
{
    [Test]
    public async Task Time_card_linked_Reviews_over_HTTP()
    {
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await client.GetByteArrayAsync("/api/attention");

        var scale = Environment.GetEnvironmentVariable("ANTIPHON_ATTENTION_SCALE") == "1";
        var taskCount = scale ? 35400 : 128;
        var now = DateTime.UtcNow.AddHours(-2);
        var callers = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var caller in callers)
            db.AgentSessions.Add(new AgentSession { Id = caller, CreatedAt = now, Status = SessionStatus.Running });
        if (!scale)
        {
            var stopped = Guid.NewGuid();
            db.AgentSessions.Add(new AgentSession { Id = stopped, CreatedAt = now, Status = SessionStatus.Stopped });
            var id = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, CreatedAt = now, CompletedAt = now, Status = AgentTaskStatus.Succeeded,
                ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = stopped, Result = "not a running caller",
            });
        }
        var project = new Project { Id = Guid.NewGuid(), Name = "attention" };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "attention" };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "review",
            Name = "Review", CardStatus = CardStatus.Review };
        db.AddRange(project, board, column);
        var cards = new List<Guid>();
        void AddCards(int count)
        {
            while (cards.Count < count)
                cards.Add(db.Cards.Add(new Card
                {
                    Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Status = CardStatus.Review,
                    Identifier = $"CARD-{1000 + cards.Count}", Title = "Review", CreatedAt = now, UpdatedAt = now,
                }).Entity.Id);
        }
        AddCards(60);
        var tasks = new List<Guid>();
        for (int i = 0; i < taskCount; i++)
        {
            var id = Guid.NewGuid();
            tasks.Add(id);
            Guid? cardId = i < 3500 ? cards[i % cards.Count] : null;
            // Only 30 of the 60 unbound Reviews have a newer verdict.
            var completed = now.AddMinutes(i < 60 ? 0 : i < 90 ? 1 : -1);
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = $"task {i}", CardId = cardId, CreatedAt = now.AddMinutes(-2), CompletedAt = completed,
                ReplyTo = AgentTaskReplyTo.Session, Status = AgentTaskStatus.Succeeded,
                ParentSessionId = callers[i % 2], Result = new string('r', 6750),
                Role = i < 3500 ? AgentTaskRole.Review : AgentTaskRole.Code,
                Stage = i < 3500 ? OrchestrationStage.Review : null,
            });
            if (i < 3500)
                db.StageOutcomes.Add(new StageOutcome
                {
                    Id = Guid.NewGuid(), StageTaskId = id, Stage = OrchestrationStage.Review,
                    Source = StageOutcomeSource.Delegate, CardId = cardId, RecordedAt = completed,
                    Outcome = i < 60 ? StageOutcomeKind.Clean : StageOutcomeKind.Found,
                    ReviewedSourceSha = i < 60 ? null : new string('a', 40),
                });
            if (scale && i < 1000)
                db.AgentTaskEvents.Add(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = id, Type = AgentTaskEventType.Landed, At = now,
                });
            if (i % 500 == 499)
            {
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (!scale)
        {
            await db.Database.ExecuteSqlRawAsync("ANALYZE \"AgentTasks\"; ANALYZE \"StageOutcomes\"; ANALYZE \"Cards\"");
            await MeasureAsync(60);
            return;
        }
        for (int i = 0; i < 2180; i++)
        {
            var at = now.AddSeconds(i);
            var taskId = tasks[i % 746];
            var message = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = callers[i % 2], Sequence = i + 1, CreatedAt = at,
                Body = new string('b', 6750), Origin = QueuedMessageOrigin.Delegation, SourceTaskId = taskId,
            };
            db.SessionQueuedMessages.Add(message);
            if (i >= 1308) continue;
            var source = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Completed, At = at };
            db.AgentTaskEvents.Add(source);
            var note = new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = taskId, SourceEventId = source.Id, Kind = LandNotificationKind.TaskCompletion,
                ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = message.AgentSessionId, Body = message.Body,
                QueueMessageId = message.Id, State = LandNotificationState.Queued, CreatedAt = at, NextAttemptAt = at,
            };
            message.SourceLandNotificationId = note.Id;
            db.AgentTaskLandNotifications.Add(note);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        for (int i = 0; i < 10; i++)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTaskEvents" ("Id","AgentTaskId","Type","At","Detail","IsLandTerminal")
            SELECT gen_random_uuid(), t."Id", {(int)AgentTaskEventType.Created}, {now}, 'seed', false
            FROM "AgentTasks" t;
            """);
        for (int start = 0; start < 150000; start += 10000)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "TranscriptEntries" ("Id","AgentSessionId","Kind","Sequence","CreatedAt","Timestamp","Text")
            SELECT gen_random_uuid(), {callers[0]}, CASE WHEN n % 20 = 0 THEN 'TurnEnd' ELSE 'AssistantText' END,
                n + {start}, {now}, {now}, 'text' FROM generate_series(1, 10000) n;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            ANALYZE "AgentTasks"; ANALYZE "AgentTaskEvents"; ANALYZE "TranscriptEntries";
            ANALYZE "AgentTaskLandNotifications"; ANALYZE "SessionQueuedMessages"; ANALYZE "StageOutcomes";
            """);
        await MeasureAsync(60);
        AddCards(700);
        await db.SaveChangesAsync();
        // Spread older Reviews over the larger card set without changing the later verdicts.
        var reviews = tasks.Skip(90).Take(3500 - 90).ToArray();
        var cardIds = cards.ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "AgentTasks" t SET "CardId" = ({cardIds})[1 + (r.n % 700)]
            FROM unnest({reviews}) WITH ORDINALITY r(id, n) WHERE t."Id" = r.id;
            UPDATE "StageOutcomes" o SET "CardId" = t."CardId" FROM "AgentTasks" t WHERE o."StageTaskId" = t."Id";
            ANALYZE "AgentTasks"; ANALYZE "StageOutcomes"; ANALYZE "Cards";
            """);
        await MeasureAsync(700);

        async Task MeasureAsync(int count)
        {
            using var timing = new Timing(db);
            using var subscription = DiagnosticListener.AllListeners.Subscribe(timing);
            for (int sample = 0; sample < (scale ? 3 : 1); sample++)
            {
                var timer = Stopwatch.StartNew();
                var data = await client.GetByteArrayAsync("/api/attention");
                Console.WriteLine($"CARD-2833 cards={count} HTTP ms={timer.Elapsed.TotalMilliseconds:F1} bytes={data.Length}");
                using var json = JsonDocument.Parse(data);
                if (sample == 0)
                {
                    var kinds = json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("kind").GetString()).ToList();
                    Console.WriteLine($"CARD-2833 items={kinds.Count} " + string.Join(", ", kinds.GroupBy(k => k).Select(g => $"{g.Key}={g.Count()}")));
                    kinds.Count(k => k == "ReviewEvidenceUnbound").ShouldBe(30);
                    kinds.Count(k => k == "LandOutcomeUnconfirmed").ShouldBe(scale ? 746 : 0);
                    kinds.Count(k => k == "LandLegacyUnverified").ShouldBe(scale ? 1000 : 0);
                    var callerRows = json.RootElement.GetProperty("items").EnumerateArray()
                        .Where(i => i.GetProperty("kind").GetString() == "CallerNoteUndelivered").ToList();
                    callerRows.Count(i => i.GetProperty("messageId").ValueKind == JsonValueKind.String).ShouldBe(scale ? 872 : 0);
                    callerRows.Count(i => i.GetProperty("title").GetString() == "Unread delegate reports").ShouldBe(2);
                    callerRows.Count.ShouldBe(scale ? 874 : 2);
                }
            }
            var attention = scope.ServiceProvider.GetRequiredService<AttentionService>();
            var serviceTimer = Stopwatch.StartNew();
            var feed = await timing.MeasureAsync(() => attention.GetAsync(default));
            Console.WriteLine($"CARD-2833 service ms={serviceTimer.Elapsed.TotalMilliseconds:F1} items={feed.Items.Count}");
            await timing.SummarizeAsync(taskCount);
        }
    }

    private sealed class Timing(AppDbContext measured) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        // The feed reads on several contexts at once. Its commands are the ones that run in the flow of the measured call,
        // whichever context they use; the host's own background work is not in that flow.
        private readonly AsyncLocal<bool> _measuring = new();
        private readonly Lock _lock = new();
        private readonly HashSet<DbContext> _contexts = [];
        private IDisposable? _events;
        private NpgsqlCommand? _unread;
        private readonly List<(double Duration, string Sql)> _rows = [];
        public async Task<T> MeasureAsync<T>(Func<Task<T>> call)
        {
            _measuring.Value = true;
            return await call();
        }
        public void OnNext(DiagnosticListener source)
        {
            if (source.Name == "Microsoft.EntityFrameworkCore")
                _events = source.Subscribe(this, name => name.EndsWith(".CommandExecuted"));
        }
        public void OnNext(KeyValuePair<string, object?> entry)
        {
            if (!_measuring.Value || entry.Value is not CommandExecutedEventData { Context: { } context } command) return;
            var sql = command.Command.CommandText;
            using var held = _lock.EnterScope();
            _contexts.Add(context);
            _rows.Add((command.Duration.TotalMilliseconds, sql));
            if (sql.Contains("ReceivedReportCompletedAt") && sql.Contains("GROUP BY"))
            {
                _unread = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + sql,
                    (NpgsqlConnection)measured.Database.GetDbConnection());
                _unread.Parameters.AddRange(command.Command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray());
            }
        }
        public async Task SummarizeAsync(int taskCount)
        {
            _contexts.Count.ShouldBeGreaterThan(1, "the sums cover every reader of the feed");
            Console.WriteLine($"CARD-2833 SQL n={_rows.Count} contexts={_contexts.Count} ms={_rows.Sum(r => r.Duration):F1}");
            foreach (var (ms, sql) in _rows.OrderByDescending(r => r.Duration).Where((r, i) =>
                i < 5 || r.Sql.Contains("StageOutcomes")))
                Console.WriteLine($"CARD-2833 {ms:F1} ms {sql[..Math.Min(140, sql.Length)].ReplaceLineEndings(" ")}");
            _unread.ShouldNotBeNull();
            await measured.Database.OpenConnectionAsync();
            try
            {
                // CARD-2940: the bound must hold whatever join the planner picks. The plan follows the statistics, so a
                // query that rescans per caller under one join passed or failed by when AgentSessions was last analyzed.
                foreach (var joins in new[] { "", "enable_hashjoin = off; SET enable_mergejoin = off", "enable_nestloop = off" })
                {
                    await SetAsync("RESET ALL" + (joins.Length > 0 ? "; SET " + joins : ""));
                    using var plan = JsonDocument.Parse((string)(await _unread.ExecuteScalarAsync())!);
                    var visits = TaskRows(plan.RootElement[0].GetProperty("Plan"));
                    Console.WriteLine($"CARD-2833 unread task rows={visits} planner='{joins}'");
                    visits.ShouldBeInRange(1L, taskCount + 1L, $"scan ended tasks at most once across both callers (planner '{joins}')");
                }
            }
            finally
            {
                await SetAsync("RESET ALL");
                await measured.Database.CloseConnectionAsync();
            }
        }
        private async Task SetAsync(string sql)
        {
            using var command = new NpgsqlCommand(sql, (NpgsqlConnection)measured.Database.GetDbConnection());
            await command.ExecuteNonQueryAsync();
        }
        private static long TaskRows(JsonElement node)
        {
            long Value(string name) => node.TryGetProperty(name, out var value) ? (long)value.GetDouble() : 0;
            var own = node.TryGetProperty("Relation Name", out var table) && table.GetString() == "AgentTasks"
                ? (Value("Actual Rows") + Value("Rows Removed by Filter")) * Value("Actual Loops") : 0;
            return own + (node.TryGetProperty("Plans", out var children) ? children.EnumerateArray().Sum(TaskRows) : 0);
        }

        public void Dispose()
        {
            _events?.Dispose();
            _unread?.Dispose();
        }
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
