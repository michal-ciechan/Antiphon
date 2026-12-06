using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskReportTurnStoreTests
{
    [Test]
    public async Task Selector_reads_keep_turn_end_order_the_ceiling_and_the_text_windows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.Add(session);
        db.TranscriptEntries.AddRange(
            Row(session.Id, 1, TranscriptKinds.UserPrompt, "brief", null, at),
            Row(session.Id, 2, TranscriptKinds.AssistantText, "a", "msg_a", at),
            Row(session.Id, 3, TranscriptKinds.ToolCall, null, "msg_a", at),
            Row(session.Id, 4, TranscriptKinds.TurnEnd, null, "msg_a", at),
            Row(session.Id, 5, TranscriptKinds.AssistantText, "b", "msg_b", at),
            Row(session.Id, 6, TranscriptKinds.AssistantText, null, "msg_b", at),
            Row(session.Id, 7, TranscriptKinds.ToolCall, null, null, at),
            Row(session.Id, 8, TranscriptKinds.TurnEnd, null, "msg_b", at),
            Row(session.Id, 9, TranscriptKinds.AssistantText, "c", "msg_a", at));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new TaskReportTurnStore(db);
        (await store.ListTurnEndsAsync(session.Id, null, default)).Select(b => b.Sequence).ShouldBe([8L, 4L]);
        (await store.ListTurnEndsAsync(session.Id, 7, default)).ShouldHaveSingleItem()
            .ShouldBe(new(4, TranscriptKinds.TurnEnd, TranscriptKinds.StopReasons.EndTurn, "msg_a"));
        (await store.ListResponseTextsAsync(session.Id, 1, null, null, default)).ShouldBe(["a", "b", "c"]);
        (await store.ListResponseTextsAsync(session.Id, 1, 9, null, default)).ShouldBe(["a", "b"]);
        (await store.ListResponseTextsAsync(session.Id, 1, null, "msg_a", default)).ShouldBe(["a", "c"]);
        (await store.ListAssistantTextsAsync(session.Id, 2, 9, default)).ShouldBe(["b"]);
        (await store.ListToolCallsAsync(session.Id, 1, default)).ShouldBe([new(3, "msg_a")], "a tool call without an api id is no sibling proof");
        (await store.ListToolCallsAsync(session.Id, 3, default)).ShouldBeEmpty();
        (await store.PromptSpans.FindSessionKindAsync(session.Id, default)).ShouldBe(AgentKind.ClaudeCode);
        store.UnitOfWork.InTransaction.ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static TranscriptEntry Row(Guid sessionId, long sequence, string kind, string? text, string? apiCallId, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Text = text, ApiCallId = apiCallId,
        StopReason = kind == TranscriptKinds.TurnEnd ? TranscriptKinds.StopReasons.EndTurn : null,
        Uuid = Guid.NewGuid().ToString("N"), Timestamp = at, CreatedAt = at,
    };
}
