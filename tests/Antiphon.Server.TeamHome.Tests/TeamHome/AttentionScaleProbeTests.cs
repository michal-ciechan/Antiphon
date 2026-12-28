using Antiphon.Server.Application.Services;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

// CARD-2833 one-off measurement, retired after the comparison. Real endpoints with the host's isolated database.
[Category("Integration")]
[NotInParallel]
[ClassDataSource<TeamHomeApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class AttentionScaleProbeTests(TeamHomeApiTests.Factory factory)
{
    [Test]
    public async Task Time_seeded_attention_and_count()
    {
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await client.GetByteArrayAsync("/api/attention");
        await client.GetByteArrayAsync("/api/needs-me/count");
        var now = DateTime.UtcNow.AddHours(-2);
        var callers = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var caller in callers)
            db.AgentSessions.Add(new AgentSession { Id = caller, CreatedAt = now, Status = SessionStatus.Running });
        var tasks = new List<Guid>();
        for (int i = 0; i < 15400; i++)
        {
            var id = Guid.NewGuid();
            tasks.Add(id);
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = $"task {i}", CreatedAt = now, CompletedAt = now,
                ReplyTo = AgentTaskReplyTo.Session, Status = AgentTaskStatus.Succeeded,
                ParentSessionId = callers[i % 2], Result = new string('r', 6750),
                Role = i < 3500 ? AgentTaskRole.Review : AgentTaskRole.Code,
                Stage = i < 3500 ? OrchestrationStage.Review : null,
            });
            if (i < 3500)
                db.StageOutcomes.Add(new StageOutcome
                {
                    Id = Guid.NewGuid(), StageTaskId = id, Stage = OrchestrationStage.Review,
                    Source = StageOutcomeSource.Delegate, Outcome = StageOutcomeKind.Found, RecordedAt = now,
                });
            if (i < 1000)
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
        using var timing = new Timing(db);
        using var subscription = DiagnosticListener.AllListeners.Subscribe(timing);
        foreach (var path in new[] { "/api/needs-me/count", "/api/attention" })
        {
            var timer = Stopwatch.StartNew();
            var data = await client.GetByteArrayAsync(path);
            Console.WriteLine($"CARD-2833 {path} ms={timer.Elapsed.TotalMilliseconds:F1} bytes={data.Length}");
            using var json = JsonDocument.Parse(data);
            if (path == "/api/attention")
            {
                var kinds = json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("kind").GetString()).ToList();
                Console.WriteLine($"CARD-2833 items={kinds.Count} " + string.Join(", ", kinds.GroupBy(k => k).Select(g => $"{g.Key}={g.Count()}")));
                kinds.Count(k => k == "LandOutcomeUnconfirmed").ShouldBe(746);
                kinds.Count(k => k == "LandLegacyUnverified").ShouldBe(1000);
                var callerRows = json.RootElement.GetProperty("items").EnumerateArray()
                    .Where(i => i.GetProperty("kind").GetString() == "CallerNoteUndelivered").ToList();
                callerRows.Count(i => i.GetProperty("messageId").ValueKind == JsonValueKind.String).ShouldBe(872);
                callerRows.Count(i => i.GetProperty("title").GetString() == "Unread delegate reports").ShouldBe(2);
                callerRows.Count.ShouldBe(874);
            }
        }
        var attention = scope.ServiceProvider.GetRequiredService<AttentionService>();
        var serviceTimer = Stopwatch.StartNew();
        var feed = await attention.GetAsync(default);
        Console.WriteLine($"CARD-2833 service ms={serviceTimer.Elapsed.TotalMilliseconds:F1} items={feed.Items.Count}");
        timing.Summarize();
    }

    private sealed class Timing(AppDbContext measured) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private IDisposable? _events;
        private readonly List<(double Duration, string Sql)> _rows = [];
        public void OnNext(DiagnosticListener source)
        {
            if (source.Name == "Microsoft.EntityFrameworkCore")
                _events = source.Subscribe(this, name => name.EndsWith(".CommandExecuted"));
        }
        public void OnNext(KeyValuePair<string, object?> entry)
        {
            if (entry.Value is CommandExecutedEventData command && command.Context == measured)
                _rows.Add((command.Duration.TotalMilliseconds, command.Command.CommandText));
        }
        public void Summarize()
        {
            Console.WriteLine($"CARD-2833 SQL n={_rows.Count} ms={_rows.Sum(r => r.Duration):F1}");
            foreach (var (ms, sql) in _rows.OrderByDescending(r => r.Duration).Take(10))
                Console.WriteLine($"CARD-2833 {ms:F1} ms {sql[..Math.Min(140, sql.Length)].ReplaceLineEndings(" ")}");
            _rows.Clear();
        }
        public void Dispose() => _events?.Dispose();
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
