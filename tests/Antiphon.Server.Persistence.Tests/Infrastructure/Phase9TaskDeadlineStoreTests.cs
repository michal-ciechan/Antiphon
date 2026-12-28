using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskDeadlineStoreTests
{
    [Test]
    public async Task Deadline_reads_answer_the_gate_launch_heartbeat_tail_and_working_state_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, at);
        session.LaunchResumedAt = at.AddMinutes(3);
        session.CodexTokenCountAt = at.AddMinutes(7);
        var grok = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, at);
        grok.GrokRulesState = GrokRulesState.Pending;
        var reread = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, at);
        reread.GrokRulesState = GrokRulesState.Pending;
        reread.GrokRulesReadyAt = at;
        var failed = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, at);
        failed.GrokRulesState = GrokRulesState.Failed;
        failed.GrokRulesReadyAt = at;
        db.AgentSessions.AddRange(session, grok, reread, failed);
        db.TranscriptEntries.AddRange(
            Entry(session.Id, 1, TranscriptKinds.UserPrompt, at.AddMinutes(1)),
            Entry(session.Id, 2, TranscriptKinds.ToolCall, at.AddMinutes(9)),
            Entry(session.Id, 3, TranscriptKinds.AssistantText, at.AddMinutes(5)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskDeadlineStore(db);
        (await store.GrokRulesUnsettledAsync(grok.Id, default)).ShouldBeTrue();
        (await store.GrokRulesUnsettledAsync(session.Id, default)).ShouldBeFalse();
        (await store.GrokRulesUnsettledAsync(reread.Id, default)).ShouldBeFalse("a read after a compaction keeps the clocks");
        (await store.GrokRulesUnsettledAsync(failed.Id, default)).ShouldBeTrue();
        (await store.LoadLaunchAsync(session.Id, default)).ShouldBe(new(at.AddMinutes(3), at));
        (await store.LoadLaunchAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.LoadCodexTokenCountAsync(session.Id, default)).ShouldBe(at.AddMinutes(7));
        (await store.LoadCodexTokenCountAsync(grok.Id, default)).ShouldBeNull();
        (await store.LoadLastEntryAsync(session.Id, default))
            .ShouldBe(new(2, TranscriptKinds.ToolCall, at.AddMinutes(9)), "a strictly later timestamp beats the highest sequence");
        (await store.LoadLastEntryAsync(grok.Id, default)).ShouldBeNull();
        (await store.IsWorkingAsync(session.Id, default)).ShouldBeTrue("a ToolCall tail is mid-turn");
        (await store.BootReplies.FindAnsweredAsync([(session.Id, at)], default)).ShouldBe([session.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static TranscriptEntry Entry(Guid sessionId, long sequence, string kind, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind,
        Uuid = Guid.NewGuid().ToString("N"), Timestamp = at, CreatedAt = at,
    };
}
