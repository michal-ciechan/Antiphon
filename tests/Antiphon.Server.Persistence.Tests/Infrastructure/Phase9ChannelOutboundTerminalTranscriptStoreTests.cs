using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChannelOutboundTerminalTranscriptStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Session_stored_row_and_terminal_generation_reads_filter_as_the_proof_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        var failed = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, At);
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(stopped, failed, running);
        TranscriptEntry Entry(AgentSession session, long sequence, string? uuid) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Uuid = uuid,
            Kind = TranscriptKinds.AssistantText, Text = "t" + sequence, CreatedAt = At,
        };
        db.TranscriptEntries.AddRange(Entry(stopped, 1, "u-1"), Entry(stopped, 2, null), Entry(stopped, 3, "u-3"),
            Entry(stopped, 4, null), Entry(failed, 1, "u-1"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ChannelOutboundTerminalTranscriptStore(db);

        (await store.FindSessionAsync(stopped.Id, default)).ShouldNotBeNull().StartedAt.ShouldBe(At);
        (await store.FindSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        var stored = await store.ListStoredEntriesAsync(stopped.Id, ["u-1", "u-missing"], [2, 9], default);
        stored.Select(t => t.Sequence).Order().ShouldBe([1L, 2L]);
        (await store.ListStoredEntriesAsync(stopped.Id, [], [], default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.IsStillTerminalAsync(stopped.Id, At, default)).ShouldBeTrue();
        (await store.IsStillTerminalAsync(failed.Id, At, default)).ShouldBeTrue();
        (await store.IsStillTerminalAsync(stopped.Id, At.AddSeconds(1), default)).ShouldBeFalse();
        (await store.IsStillTerminalAsync(running.Id, At, default)).ShouldBeFalse();
    }
}
