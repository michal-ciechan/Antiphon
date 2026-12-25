using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="BootReplyWatchdogStore"/>, the boot-reply sweep's reads and incident add, against PostgreSQL.
/// The live sessions are tracked; the transcript and incident reads are seeded with rows on both sides of their filters and leave
/// nothing tracked; the writer store it opens is over a fresh context.
/// </summary>
[Category("Integration")]
public sealed class Phase9BootReplyWatchdogStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Live_sessions_are_tracked_and_the_owner_reads_find_the_pointer_and_the_strongest_open_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var starting = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, Now);
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var stopping = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, Now);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Now);
        db.AgentSessions.AddRange(starting, running, stopping, stopped);
        var agent = new Agent { Id = Guid.NewGuid(), Name = "a", Slug = "a", AlwaysOn = true, PersistentSessionId = running.Id.ToString("D"), CreatedAt = Now, UpdatedAt = Now };
        db.Agents.Add(agent);
        db.AgentTasks.AddRange(
            Phase9Rows.Task(Now, running.Id, status: AgentTaskStatus.Blocked),
            Phase9Rows.Task(Now, running.Id, status: AgentTaskStatus.Working),
            Phase9Rows.Task(Now, starting.Id, status: AgentTaskStatus.Succeeded));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new BootReplyWatchdogStore(db);

        var live = await store.ListLiveAsync(default);
        live.Select(s => s.Id).Order().ShouldBe(new[] { starting.Id, running.Id, stopping.Id }.Order());
        db.ChangeTracker.Entries<AgentSession>().Count().ShouldBe(3);
        db.ChangeTracker.Clear();

        (await store.ReadOwnersAsync(running.Id, default)).ShouldBe([new StandingBootOwner(agent.Id, true)]);
        (await store.ReadOwnersAsync(starting.Id, default)).ShouldBeEmpty();
        (await store.ReadTaskOwnerAsync(running.Id, default)).ShouldBe(StandingBootTaskOwner.Working);
        (await store.ReadTaskOwnerAsync(starting.Id, default)).ShouldBe(StandingBootTaskOwner.None);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Transcript_and_incident_reads_filter_by_session_sequence_and_key()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        db.AgentSessions.AddRange(session, other);
        db.TranscriptEntries.Add(Entry(session.Id, 1, TranscriptKinds.UserPrompt, Now.AddMinutes(-9), Now.AddMinutes(-10)));
        db.TranscriptEntries.Add(Entry(session.Id, 2, TranscriptKinds.QueuedUserPrompt, null, Now.AddMinutes(-8)));
        for (var sequence = 3; sequence <= 12; sequence++)
            db.TranscriptEntries.Add(Entry(session.Id, sequence, TranscriptKinds.ToolCall, null, Now));
        db.TranscriptEntries.Add(Entry(other.Id, 5, TranscriptKinds.AssistantText, null, Now));
        db.AgentIncidents.AddRange(
            Incident(session.Id, AgentIncidentKind.LivenessProbeFailed, "bootSeq=1"),
            Incident(session.Id, AgentIncidentKind.LivenessProbeFailed, "standingBoot:v1;a"),
            Incident(session.Id, AgentIncidentKind.LivenessProbeFailed, "standingBoot:v1;b"),
            Incident(other.Id, AgentIncidentKind.LivenessProbeFailed, "standingBoot:v1;c"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new BootReplyWatchdogStore(db);

        (await store.ReadRowsAfterAsync(session, 10, default)).ShouldBe(
            [new BootReplyRow(11, TranscriptKinds.ToolCall), new BootReplyRow(12, TranscriptKinds.ToolCall)]);
        (await store.ReadPromptAsync(session, 1, default)).ShouldBe(new BootReplyPromptRow { At = Now.AddMinutes(-9), Kind = TranscriptKinds.UserPrompt });
        (await store.ReadPromptAsync(session, 2, default)).ShouldBe(new BootReplyPromptRow { At = Now.AddMinutes(-8), Kind = TranscriptKinds.QueuedUserPrompt });
        (await store.ReadPromptAsync(session, 99, default)).ShouldBeNull();
        var kinds = await store.ReadKindsAfterAsync(session, 2, default);
        kinds.Count.ShouldBe(8);
        (kinds[0], kinds[^1]).ShouldBe(($"{TranscriptKinds.ToolCall}@3", $"{TranscriptKinds.ToolCall}@10"));
        (await store.IncidentExistsAsync(session, "bootSeq=1", default)).ShouldBeTrue();
        (await store.IncidentExistsAsync(other, "bootSeq=1", default)).ShouldBeFalse();
        (await store.ReadIncidentKeysAsync(session, "standingBoot:v1;", default)).Order().ShouldBe(["standingBoot:v1;a", "standingBoot:v1;b"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddIncident(Incident(other.Id, AgentIncidentKind.LivenessProbeFailed, "bootSeq=5"));
        await new EfUnitOfWork(db).SaveAsync(default);
        (await store.IncidentExistsAsync(other, "bootSeq=5", default)).ShouldBeTrue();
    }

    [Test]
    public async Task The_writer_store_is_over_a_fresh_context_and_reads_the_boot_prompt_through_the_reader()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        IBootReplyStore? seen = null;

        await using var writer = new BootReplyWatchdogStore(db).OpenWarningStore((replies, locked, clock, ct) =>
        {
            seen = replies;
            return Task.FromResult<(long PromptSequence, DateTime PromptAt)?>((7, clock));
        });

        (await writer.ReadBootPromptAsync(session, Now, default)).ShouldBe((7L, Now));
        seen.ShouldBeOfType<BootReplyStore>();
        writer.AddWarning(Incident(session.Id, AgentIncidentKind.LivenessProbeFailed, "standingBoot:v1;w"));
        await writer.UnitOfWork.SaveAsync(default);
        db.ChangeTracker.Entries<AgentIncident>().ShouldBeEmpty();
        (await new BootReplyWatchdogStore(db).IncidentExistsAsync(session, "standingBoot:v1;w", default)).ShouldBeTrue();
    }

    private static TranscriptEntry Entry(Guid sessionId, long sequence, string kind, DateTime? timestamp, DateTime created) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Timestamp = timestamp, CreatedAt = created,
    };

    private static AgentIncident Incident(Guid sessionId, AgentIncidentKind kind, string key) => new()
    {
        Id = Guid.NewGuid(), SessionId = sessionId, Kind = kind, Severity = AlertSeverity.Warning, FailureReason = key, CreatedAt = Now,
    };
}
