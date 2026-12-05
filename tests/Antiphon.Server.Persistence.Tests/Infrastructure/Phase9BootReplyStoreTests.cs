using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9BootReplyStoreTests
{
    [Test]
    public async Task Reply_probe_respects_each_clock_and_excludes_the_rules_turn()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var grok = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, at);
        var claude = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.AddRange(grok, claude);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = grok.Id, RulesRefreshKey = "rules",
            RulesPromptSequence = 1, RulesTurnEndSequence = 3,
        });
        db.TranscriptEntries.AddRange(
            Entry(grok.Id, 2, TranscriptKinds.AssistantText),
            Entry(grok.Id, 3, TranscriptKinds.TurnEnd),
            Entry(claude.Id, 1, TranscriptKinds.UserPrompt),
            Entry(claude.Id, 2, TranscriptKinds.Thinking));
        await db.SaveChangesAsync();

        var store = new BootReplyStore(db);
        var sessions = new[] { (grok.Id, at), (claude.Id, at) };
        (await store.FindAnsweredAsync(sessions, default)).ShouldBe(new[] { claude.Id });
        (await store.FindAnsweredAsync([(claude.Id, at.AddMinutes(1))], default)).ShouldBeEmpty();
        (await store.ReadPromptsAsync(claude.Id, at, default)).ShouldHaveSingleItem().Sequence.ShouldBe(1);

        db.TranscriptEntries.Add(Entry(grok.Id, 4, TranscriptKinds.AssistantText));
        await db.SaveChangesAsync();
        var answered = await store.FindAnsweredAsync(sessions, default);
        answered.SetEquals([grok.Id, claude.Id]).ShouldBeTrue();

        TranscriptEntry Entry(Guid id, long sequence, string kind) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = id, Sequence = sequence,
            Uuid = Guid.NewGuid().ToString("N"), Kind = kind, CreatedAt = at,
        };
    }
}
