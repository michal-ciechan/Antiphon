using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #185: after the migration a schedule carries its idle-aware flags, its event trigger, the armed event and who made
/// it (with the creator-end policy and note), a fire carries the event that armed it, and an agent carries its owner; older
/// rows read as before (creator Unknown, the policy Disable, no trigger). A schedule round-trips through AppDbContext and
/// is found by its trigger and its creating task.
/// </summary>
[Category("Integration")]
public sealed class ScheduleTriggersSchemaTests
{
    [Test]
    public async Task Migrated_schedule_columns_round_trip_a_triggered_owned_schedule_and_its_fire()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207081517_AddScheduleTriggersAndOwnership");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name IN ('Schedules', 'ScheduleFires', 'Agents')
            """).ToListAsync();
        columns.ShouldContain("Schedules.WaitForIdle:boolean:NO");
        columns.ShouldContain("Schedules.SkipIfActive:boolean:NO");
        columns.ShouldContain("Schedules.TriggerEvent:integer:YES");
        columns.ShouldContain("Schedules.TriggerSubject:character varying:YES");
        columns.ShouldContain("Schedules.TriggerFilter:character varying:YES");
        columns.ShouldContain("Schedules.TriggerOnce:boolean:NO");
        columns.ShouldContain("Schedules.PendingEventJson:text:YES");
        columns.ShouldContain("Schedules.CreatorKind:integer:NO");
        columns.ShouldContain("Schedules.CreatorLogin:character varying:YES");
        columns.ShouldContain("Schedules.CreatorTaskId:uuid:YES");
        columns.ShouldContain("Schedules.CreatorSessionId:uuid:YES");
        columns.ShouldContain("Schedules.CreatorAgentId:uuid:YES");
        columns.ShouldContain("Schedules.CreatorByoaKeyId:uuid:YES");
        columns.ShouldContain("Schedules.OnCreatorEnd:integer:NO");
        columns.ShouldContain("Schedules.CreatorEndedAt:timestamp with time zone:YES");
        columns.ShouldContain("Schedules.CreatorEndNote:character varying:YES");
        columns.ShouldContain("ScheduleFires.EventJson:text:YES");
        columns.ShouldContain("Agents.OwnerLogin:character varying:YES");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'Schedules'
            """).ToListAsync();
        indexes.ShouldContain("IX_Schedules_TriggerEvent_TriggerSubject");
        indexes.ShouldContain("IX_Schedules_CreatorTaskId");
        indexes.ShouldContain("IX_Schedules_CreatorByoaKeyId");

        var now = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "alice-bot", Slug = $"alice-{Guid.NewGuid():N}"[..16], WorkingDirectory = "/srv/alice", OwnerLogin = "alice",
            CreatedAt = now, UpdatedAt = now,
        };
        var task = Guid.NewGuid();
        var triggered = new Schedule
        {
            Id = Guid.NewGuid(), Name = "on build", Kind = ScheduleKind.Prompt, Repeat = ScheduleRepeat.Event, TimeZoneId = "UTC",
            AgentId = agent.Id, PromptText = "Build: {{task.result}}", WaitForIdle = true, SkipIfActive = true,
            TriggerEvent = ScheduleTriggerEvent.TaskFinished, TriggerSubject = task.ToString("D"), TriggerFilter = "Succeeded", TriggerOnce = true,
            PendingEventJson = """{"task.result":"green"}""", NextFireAt = now,
            CreatorKind = ScheduleCreatorKind.Task, CreatorTaskId = Guid.NewGuid(), CreatorSessionId = Guid.NewGuid(), CreatorAgentId = agent.Id,
            OnCreatorEnd = ScheduleCreatorEndPolicy.HandOver, CreatorEndNote = "handed over to parent task x: creating task y finished (Succeeded)",
            CreatedAt = now, UpdatedAt = now,
        };
        var legacy = new Schedule
        {
            Id = Guid.NewGuid(), Name = "old", Kind = ScheduleKind.Prompt, Repeat = ScheduleRepeat.Daily, TimeZoneId = "UTC", AtLocal = "09:00",
            CreatedAt = now, UpdatedAt = now,
        };
        db.Agents.Add(agent);
        db.Schedules.AddRange(triggered, legacy);
        db.ScheduleFires.Add(new ScheduleFire
        {
            Id = Guid.NewGuid(), ScheduleId = triggered.Id, FireNumber = 1, DueAt = now, ClaimedAt = now, EventJson = """{"event.kind":"TaskFinished"}""",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var read = await db.Schedules.Include(s => s.Agent).SingleAsync(s => s.TriggerEvent == ScheduleTriggerEvent.TaskFinished && s.TriggerSubject == task.ToString("D"));
        (read.Id, read.WaitForIdle, read.SkipIfActive, read.TriggerFilter, read.TriggerOnce, read.PendingEventJson)
            .ShouldBe((triggered.Id, true, true, "Succeeded", true, triggered.PendingEventJson));
        (read.CreatorKind, read.CreatorTaskId, read.OnCreatorEnd, read.CreatorEndNote, read.Agent!.OwnerLogin)
            .ShouldBe((ScheduleCreatorKind.Task, triggered.CreatorTaskId, ScheduleCreatorEndPolicy.HandOver, triggered.CreatorEndNote, "alice"));
        (await db.Schedules.CountAsync(s => s.CreatorTaskId == triggered.CreatorTaskId)).ShouldBe(1);
        (await db.ScheduleFires.SingleAsync(f => f.ScheduleId == triggered.Id)).EventJson.ShouldBe("""{"event.kind":"TaskFinished"}""");

        var old = await db.Schedules.SingleAsync(s => s.Id == legacy.Id);
        (old.CreatorKind, old.OnCreatorEnd, old.TriggerEvent, old.WaitForIdle).ShouldBe(
            (ScheduleCreatorKind.Unknown, ScheduleCreatorEndPolicy.Disable, (ScheduleTriggerEvent?)null, false));
    }
}
