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
/// CARD-1729 Phase 9: the <see cref="AttentionStore"/> reads with a projection, a grouping, a join, a correlated
/// subquery or a LIKE floor, against real rows. The remaining reads are single-table filters moved unchanged.
/// </summary>
[Category("Integration")]
public sealed class Phase9AttentionStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Session_task_and_pending_intent_reads_project_group_and_join_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var held = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-2));
        var idle = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-2));
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Now.AddHours(-2));
        db.AgentSessions.AddRange(held, idle, stopped);
        var failed = Phase9Rows.Task(Now.AddHours(-1), sessionId: held.Id, status: AgentTaskStatus.Failed);
        var working = Phase9Rows.Task(Now.AddHours(-1), sessionId: held.Id, status: AgentTaskStatus.Working);
        var failedOnStopped = Phase9Rows.Task(Now.AddHours(-1), sessionId: stopped.Id, status: AgentTaskStatus.Failed);
        db.AgentTasks.AddRange(failed, working, failedOnStopped);
        AgentIncident Intent(Guid sessionId, string reason, DateTime at) => new()
        {
            Id = Guid.NewGuid(), SessionId = sessionId, Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
            Severity = AlertSeverity.Warning, Message = "m", FailureReason = reason, CreatedAt = at,
        };
        var oldest = Intent(idle.Id, RunnerSlotIntentMarkers.Pending + "release:a", Now.AddMinutes(-30));
        db.AgentIncidents.AddRange(
            oldest,
            Intent(idle.Id, RunnerSlotIntentMarkers.KillGeneration + "server2:1", Now.AddMinutes(-20)),
            Intent(idle.Id, RunnerSlotIntentMarkers.Pending + "release:late", Now.AddMinutes(10)),
            Intent(held.Id, "closed:release", Now.AddMinutes(-30)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AttentionStore(db);

        var debt = await store.LoadPendingReleaseDebtAsync(Now, default);
        debt.Keys.ShouldBe([idle.Id]);
        debt[idle.Id].Count.ShouldBe(2);
        debt[idle.Id].Kills.ShouldBe(1);
        debt[idle.Id].Oldest.Id.ShouldBe(oldest.Id);

        (await store.ListFailedTaskHeldSessionIdsAsync(
            [SessionStatus.Created, SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping], default))
            .ShouldBe([held.Id]);
        (await store.LoadSessionsAsync([held.Id, idle.Id], default)).Keys.ShouldBe([held.Id, idle.Id], ignoreOrder: true);
        (await store.ListSessionsWithOpenTasksAsync([held.Id, idle.Id], default)).ShouldBe([held.Id]);
        (await store.ListUnownedSessionCandidatesAsync(Now, default)).Select(s => s.Id).ShouldBe([idle.Id]);
        (await store.LoadReleaseTasksAsync([failed.Id], default))[failed.Id]
            .ShouldBe(new AttentionReleaseTaskRow(failed.Id, null, failed.Attempt, AgentTaskStatus.Failed));
        (await store.LoadSessionKindsAsync([held.Id], default)).ShouldBe(new Dictionary<Guid, string> { [held.Id] = "Codex" });
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Transcript_windows_follow_the_like_floor_the_weak_arm_pages_and_the_phrase_probe()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-1));
        db.AgentSessions.Add(session);
        TranscriptEntry Entry(long sequence, string kind, string? text) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Kind = kind, Text = text,
            CreatedAt = Now.AddSeconds(sequence),
        };
        db.TranscriptEntries.AddRange(
            Entry(1, TranscriptKinds.AssistantText, "before"),
            Entry(2, TranscriptKinds.UserPrompt, "please read brief"),
            Entry(3, TranscriptKinds.AssistantText, "I cannot read the file"),
            Entry(4, TranscriptKinds.ToolCall, "tool"),
            Entry(5, TranscriptKinds.UserPrompt, "next turn"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AttentionStore(db);

        (await store.ListStrongInputWindowAsync(session.Id, ["%r%e%a%d%"], default)).Select(r => r.Sequence)
            .ShouldBe([2L, 3L, 5L]);
        (await store.ListStrongInputWindowAsync(session.Id, ["%nomatch%"], default)).ShouldBeEmpty();
        var prompts = await store.ListWeakArmPromptsAsync(session.Id, default);
        prompts.Select(p => p.Sequence).ShouldBe([2L, 5L]);
        var receipt = new AttentionTranscriptRow(prompts[0].Sequence, prompts[0].Kind, "", prompts[0].At);
        (await store.ListWeakArmAssistantsAsync(session.Id, receipt, default)).Select(r => r.Text).ShouldBe(["I cannot read the file"]);
        (await store.ListWeakArmPhraseRowsAsync(session.Id, 0, ["CANNOT READ"], default)).Select(r => r.Sequence).ShouldBe([3L]);
        (await store.ListWeakArmFullWindowAsync(session.Id, receipt, default)).Select(r => r.Sequence).ShouldBe([2L, 3L, 5L]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
