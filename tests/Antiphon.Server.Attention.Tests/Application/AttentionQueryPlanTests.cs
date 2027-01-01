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

namespace Antiphon.Tests.Application;

/// <summary>Two reads of the attention feed that took most of its time on a grown database.</summary>
[Category("Integration")]
public sealed class AttentionQueryPlanTests
{
    private static readonly DateTime At = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Historical_land_events_come_from_their_index_and_not_from_every_event()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Finished(AgentTaskStatus.Succeeded, Guid.NewGuid());
        db.AgentTasks.Add(task);
        db.AgentTaskEvents.AddRange(AttentionService.HistoricalLandEventTypes.Select(type => new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = type, Detail = "old", At = At,
        }));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "At", "Type", "Detail", "IsLandTerminal")
            SELECT gen_random_uuid(), {task.Id}, {At}, {(int)AgentTaskEventType.Check}, 'check', false FROM generate_series(1, 20000);
            """);
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"AgentTaskEvents\"");
        // An index that an operator has already built must pass the same identity check on upgrade.
        await db.Database.ExecuteSqlRawAsync(HotProbeIndexes.EnsureHistoricalLandSql);

        var plan = new Plan();
        await using var feed = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, plan));
        var groups = await new AttentionStore(feed).ListHistoricalLandGroupsAsync(AttentionService.HistoricalLandEventTypes, 3, default);

        groups.Sum(g => g.Count).ShouldBe(AttentionService.HistoricalLandEventTypes.Length);
        plan.Text.ShouldContain(HotProbeIndexes.HistoricalLandName);
        plan.Pages.ShouldBeLessThan(100, "20,000 events fill more than 200 pages");
    }

    [Test]
    public async Task Owed_reports_read_a_delivered_snapshot_only_for_a_canceled_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var caller = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession { Id = caller, CreatedAt = At, Status = SessionStatus.Running });
        for (var i = 0; i < 200; i++)
        {
            var task = Finished(i == 0 ? AgentTaskStatus.Canceled : AgentTaskStatus.Succeeded, caller);
            var source = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Completed, Detail = "done", At = At.AddHours(-1),
            };
            db.AddRange(task, source, Note(task, source, null, confirmed: true));
        }
        await db.SaveChangesAsync();
        // 200 KB that don't compress well, so each snapshot fills some 20 pages outside its row.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "AgentTaskLandNotifications" SET "CompletionSnapshotJson" = body.json
            FROM (SELECT json_build_object('rawResult', string_agg(md5(i::text), ''))::text AS json FROM generate_series(1, 6400) i) body;
            ANALYZE "AgentTasks"; ANALYZE "AgentTaskLandNotifications"; ANALYZE "AgentTaskEvents";
            """);

        var plan = new Plan();
        await using var feed = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, plan));
        var group = (await new AttentionStore(feed).ListOwedReportGroupsAsync(At.AddHours(1), default)).Single();

        group.Count.ShouldBe(200);
        Console.WriteLine($"pages read: {plan.Pages}");
        plan.Pages.ShouldBeLessThan(2000, "200 snapshots fill at least 4,000 pages");
    }

    [Test]
    public async Task The_same_reports_are_owed_for_every_status_and_every_kind_of_note()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var identical = JsonSerializer.Serialize(new { rawResult = "the report" });
        var different = JsonSerializer.Serialize(new { rawResult = "another report" });
        (string Name, string? Snapshot, bool Confirmed, bool OfThisSettlement)?[] notes =
        [
            null, ("identical", identical, true, false), ("different", different, true, false),
            ("unconfirmed", identical, false, false), ("malformed", "not-json", true, false), ("empty", null, true, false),
            ("of this settlement", different, true, true),
        ];
        var statuses = new Dictionary<Guid, AgentTaskStatus>();
        var expected = new Dictionary<Guid, (string Name, Func<AgentTaskStatus, bool> Owed)>();
        foreach (var status in Enum.GetValues<AgentTaskStatus>())
        foreach (var note in notes)
        {
            // A caller of its own for each case, so the group of that caller says whether the report is owed.
            var caller = Guid.NewGuid();
            db.AgentSessions.Add(new AgentSession { Id = caller, CreatedAt = At, Status = SessionStatus.Running });
            var task = Finished(status, caller);
            db.AgentTasks.Add(task);
            statuses[caller] = status;
            expected[caller] = ($"{status}, note {note?.Name ?? "none"}", now =>
                now is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Blocked or AgentTaskStatus.Canceled
                && note is not { Confirmed: true, OfThisSettlement: true }
                && !(now == AgentTaskStatus.Canceled && note is { Confirmed: true } n && n.Snapshot == identical));
            if (note is not { } told) continue;
            var source = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Completed, Detail = "done",
                At = told.OfThisSettlement ? At : At.AddHours(-1),
            };
            db.AddRange(source, Note(task, source, told.Snapshot, told.Confirmed));
        }
        await db.SaveChangesAsync();

        (await Owed()).ShouldBe(Expected(caller => statuses[caller]));

        // A task whose note was already confirmed, and that was canceled afterwards.
        await db.AgentTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        (await Owed()).ShouldBe(Expected(_ => AgentTaskStatus.Canceled), "then canceled");

        string[] Expected(Func<Guid, AgentTaskStatus> status) =>
            [.. expected.Where(e => e.Value.Owed(status(e.Key))).Select(e => e.Value.Name).Order()];
        async Task<string[]> Owed() =>
            [.. (await new AttentionStore(db).ListOwedReportGroupsAsync(At.AddHours(1), default)).Select(g => expected[g.SessionId].Name).Order()];
    }

    private static AgentTask Finished(AgentTaskStatus status, Guid caller)
    {
        var id = Guid.NewGuid();
        return new()
        {
            Id = id, RootTaskId = id, Title = status.ToString(), Status = status, Role = AgentTaskRole.Code, Result = "the report",
            ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = caller, CreatedAt = At.AddDays(-1), CompletedAt = At,
        };
    }

    private static AgentTaskLandNotification Note(AgentTask task, AgentTaskEvent source, string? snapshot, bool confirmed) => new()
    {
        Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id, Kind = LandNotificationKind.TaskCompletion,
        ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = task.ParentSessionId, Body = "note", ContentDigest = "digest",
        CreatedAt = At, NextAttemptAt = At, CompletionSnapshotJson = snapshot,
        State = confirmed ? LandNotificationState.Confirmed : LandNotificationState.Queued,
        ConfirmedAt = confirmed ? At : null, ConfirmingPromptSequence = confirmed ? 7 : null,
    };

    private sealed class Plan : DbCommandInterceptor
    {
        internal string Text { get; private set; } = "";
        internal int Pages { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await using var explain = ((NpgsqlCommand)command).Clone();
            explain.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + command.CommandText;
            Text = (string)(await explain.ExecuteScalarAsync(ct))!;
            using var json = JsonDocument.Parse(Text);
            var root = json.RootElement[0].GetProperty("Plan");
            Pages = root.GetProperty("Shared Hit Blocks").GetInt32() + root.GetProperty("Shared Read Blocks").GetInt32();
            return result;
        }
    }
}
