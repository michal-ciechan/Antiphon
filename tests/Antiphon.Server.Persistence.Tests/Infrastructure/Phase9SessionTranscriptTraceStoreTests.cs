using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionTranscriptTraceStoreTests
{
    [Test]
    public async Task Header_and_rows_are_untracked_in_sequence_order_capped_with_text_on_request()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        session.EndedAt = at.AddMinutes(9);
        session.EffectiveModelId = "claude-opus-4";
        db.AgentSessions.Add(session);
        db.TranscriptEntries.AddRange(
            Entry(session.Id, 3, TranscriptKinds.ToolCall, "tool text", at.AddMinutes(3)),
            Entry(session.Id, 1, TranscriptKinds.UserPrompt, "prompt text", at.AddMinutes(1)),
            Entry(session.Id, 2, TranscriptKinds.CompactBoundary, "boundary", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SessionTranscriptTraceStore(db);
        (await store.FindSessionAsync(session.Id, default)).ShouldBe(new(session.Id, session.DefinitionName,
            AgentKind.ClaudeCode, SessionStatus.Stopped, at, at, at.AddMinutes(9), "claude-opus-4"));
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();

        var plain = await store.ListRowsAsync(session.Id, 2, includeText: false, default);
        plain.Select(r => r.Sequence).ShouldBe([1L, 2L]);
        plain[0].Text.ShouldBeNull();
        plain[0].TextChars.ShouldBe("prompt text".Length);
        plain[1].BoundaryText.ShouldBe("boundary");
        plain[1].Time.ShouldBe(DateTime.UnixEpoch.AddDays(2), "a row without a timestamp takes its ingestion time");
        var full = await store.ListRowsAsync(session.Id, 10, includeText: true, default);
        full.Select(r => r.Text).ShouldBe(["prompt text", "boundary", "tool text"]);
        full[2].ToolInput.ShouldBe("{\"file\":\"a\"}");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static TranscriptEntry Entry(Guid sessionId, long sequence, string kind, string text, DateTime? timestamp) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Text = text,
        Timestamp = timestamp, CreatedAt = DateTime.UnixEpoch.AddDays(2), ToolInput = "{\"file\":\"a\"}",
    };
}
