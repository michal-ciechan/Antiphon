using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9OrchestratorInstructionsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// CARD-2941. case: one statement answers for all sessions, each from its last line. mutation: return to a maximum per
    /// session, or drop the order. red: the statement groups the whole history, or an older line answers.
    /// </summary>
    [Test]
    public async Task Activity_is_read_once_from_the_last_line_of_requested_sessions_and_includes_resumes_without_transcripts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var commands = new List<string>();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(schema.ConnectionString))
            .LogTo(commands.Add, [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted]).Options;
        await using var db = new AppDbContext(options);
        var active = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var resumed = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        resumed.LaunchResumedAt = At.AddHours(1);
        db.AddRange(active, resumed, Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At));
        db.TranscriptEntries.AddRange(
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = active.Id, Sequence = 1, Kind = TranscriptKinds.UserPrompt, CreatedAt = At.AddMinutes(2) },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = active.Id, Sequence = 2, Kind = TranscriptKinds.TurnEnd, CreatedAt = At.AddMinutes(5) });
        await db.SaveChangesAsync();
        commands.Clear();

        var rows = await new OrchestratorInstructionsStore(db).ListSessionsAsync([active.Id, resumed.Id, active.Id], default);
        rows.Count.ShouldBe(2);
        rows.Single(row => row.Id == active.Id).LastActiveAt.ShouldBe(At.AddMinutes(5));
        rows.Single(row => row.Id == resumed.Id).LastActiveAt.ShouldBe(resumed.LaunchResumedAt);
        var statement = commands.ShouldHaveSingleItem();
        statement.ShouldContain("LIMIT 1");
        statement.ShouldNotContain("GROUP BY");
        statement.ShouldNotContain("max(");
    }

    [Test]
    public async Task Fleet_row_population_and_notice_reads_keep_their_tracking_and_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        running.OrchestratorInstructionsVersion = "v1";
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var orchestrator = Agent("oi-orchestrator", running.Id.ToString("D"));
        orchestrator.PolicyRefreshMode = PolicyRefreshMode.Off;
        var check = Agent("oi-check", null);
        check.StandingSpecialistRole = AgentTaskRole.Check;
        db.AddRange(running, other, orchestrator, check);
        db.AgentBundleAttachments.AddRange(
            new AgentBundleAttachment { AgentId = orchestrator.Id, BundleKey = IOrchestratorInstructionsStore.OrchestratorBundleKey, Position = 0, CreatedAt = At },
            new AgentBundleAttachment { AgentId = check.Id, BundleKey = "worker", Position = 0, CreatedAt = At });
        var working = Phase9Rows.Task(At, other.Id, status: AgentTaskStatus.Working);
        working.Kind = AgentTaskKind.Orchestrator;
        db.AgentTasks.AddRange(working, Phase9Rows.Task(At, other.Id, status: AgentTaskStatus.Dispatched),
            Phase9Rows.Task(At, other.Id, status: AgentTaskStatus.Succeeded));
        SessionQueuedMessage Message(Guid sessionId, QueuedMessageStatus status, string? header) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Origin = QueuedMessageOrigin.System, Status = status,
            NoteHeader = header, Body = "b", CreatedAt = At,
        };
        db.TranscriptEntries.AddRange(
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = running.Id, Sequence = 1, Kind = TranscriptKinds.UserPrompt, CreatedAt = At.AddMinutes(5) },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = running.Id, Sequence = 2, Kind = TranscriptKinds.TurnEnd, CreatedAt = At.AddMinutes(7) },
            new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = other.Id, Sequence = 1, Kind = TranscriptKinds.TurnEnd, CreatedAt = At.AddHours(1) });
        var pending = Message(running.Id, QueuedMessageStatus.Pending, IOrchestratorInstructionsStore.NoteHeader);
        db.SessionQueuedMessages.AddRange(pending,
            Message(running.Id, QueuedMessageStatus.Sent, IOrchestratorInstructionsStore.NoteHeader),
            Message(running.Id, QueuedMessageStatus.Pending, "[other]"),
            Message(other.Id, QueuedMessageStatus.Pending, IOrchestratorInstructionsStore.NoteHeader));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new OrchestratorInstructionsStore(db);

        (await store.ReadStateAsync(default)).ShouldBeNull();
        (await store.FindStateAsync(default)).ShouldBeNull();
        (await store.ListOrchestratorBundleAgentIdsAsync(default)).ShouldBe([orchestrator.Id]);
        var agents = await store.ListAgentsAsync(default);
        agents.ShouldContain(new OrchestratorInstructionsAgentRow(orchestrator.Id, false, null, running.Id.ToString("D"), PolicyRefreshMode.Off));
        agents.ShouldContain(new OrchestratorInstructionsAgentRow(check.Id, false, AgentTaskRole.Check, null, null));
        (await store.ListActiveTasksAsync(default)).OrderBy(t => t.Status).ShouldBe([
            new OrchestratorInstructionsTask(AgentTaskKind.Worker, AgentTaskStatus.Dispatched, other.Id),
            new OrchestratorInstructionsTask(AgentTaskKind.Orchestrator, AgentTaskStatus.Working, other.Id),
        ]);
        (await store.ListSessionsAsync([running.Id], default)).ShouldBe([
            new OrchestratorInstructionsSession(running.Id, running.StandingAgentId, SessionStatus.Running, running.SessionBackend, null, "v1",
                At.AddMinutes(7)),
        ], "last activity is its own newest transcript row, not another session's");
        await db.TranscriptEntries.Where(entry => entry.AgentSessionId == running.Id).ExecuteDeleteAsync();
        (await store.ListSessionsAsync([running.Id], default)).ShouldHaveSingleItem().LastActiveAt
            .ShouldBe(running.StartedAt, "with no transcript the start counts");
        (await store.FindAgentIdBySessionTextAsync(running.Id.ToString("D"), default)).ShouldBe(orchestrator.Id);
        (await store.FindAgentIdBySessionTextAsync(Guid.NewGuid().ToString("D"), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var sessions = await store.ListTrackedSessionsAsync([running.Id], default);
        db.Entry(sessions.ShouldHaveSingleItem()).State.ShouldBe(EntityState.Unchanged);
        var notices = await store.ListPendingNoticesAsync(running.Id, default);
        notices.ShouldHaveSingleItem().Id.ShouldBe(pending.Id);
        db.Entry(notices[0]).State.ShouldBe(EntityState.Unchanged);

        var row = new OrchestratorInstructionsState { Id = OrchestratorInstructionsState.FleetId, Version = "abcd", Revision = 1, Body = "b" };
        store.AddState(row);
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), Kind = AgentIncidentKind.OrchestratorInstructionsRegenerated, Severity = AlertSeverity.Info,
            Message = "m", CreatedAt = At,
        });
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();
        (await store.ReadStateAsync(default)).ShouldNotBeNull().Version.ShouldBe("abcd");
        db.ChangeTracker.Entries().ShouldBeEmpty();
        var tracked = (await store.FindStateAsync(default)).ShouldNotBeNull();
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
    }

    private static Agent Agent(string name, string? persistentSessionId) => new()
    {
        Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
        Status = AgentStatus.Running, ModelLevel = AgentModelLevel.High, PersistentSessionId = persistentSessionId,
        CreatedAt = At, UpdatedAt = At,
    };
}
