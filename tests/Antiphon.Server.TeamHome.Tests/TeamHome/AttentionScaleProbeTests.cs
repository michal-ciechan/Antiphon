using System.Data.Common;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

// CARD-2833 one-off measurement, retired after the comparison. Real endpoints with the host's isolated database.
[Category("Integration")]
[NotInParallel]
[ClassDataSource<AttentionScaleProbeTests.Factory>(Shared = SharedType.PerClass)]
public sealed class AttentionScaleProbeTests(AttentionScaleProbeTests.Factory factory)
{
    public sealed class Factory : AntiphonWebAppFactory
    {
        public readonly Timings Reader = new();
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s => { s.AllowViewerHeader = true; s.DefaultViewerLogin = null; });
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(Reader));
        }
    }

    public sealed class Timings : DbCommandInterceptor
    {
        public Stopwatch? Request;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Reads = new();
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (Request is {} timer)
                Reads.Enqueue($"SQL-2833 start={timer.ElapsedMilliseconds} from={string.Join(' ', System.Text.RegularExpressions.Regex.Matches(command.CommandText, @"(?:FROM|JOIN) ""(\w+)""").Select(m => m.Groups[1].Value).Distinct())}");
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData data,
            InterceptionResult result)
        {
            if (Request is {} timer)
                Reads.Enqueue($"SQL-2833 end={timer.ElapsedMilliseconds} rows={data.ReadCount}");
            return result;
        }
    }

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
        foreach (var path in new[] { "/api/needs-me/count", "/api/attention", "/api/attention" })
        {
            var timer = Stopwatch.StartNew();
            factory.Reader.Request = timer;
            var data = await client.GetByteArrayAsync(path);
            timer.Stop();
            factory.Reader.Request = null;
            while (factory.Reader.Reads.TryDequeue(out var line)) Console.WriteLine(line);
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
    }
}
