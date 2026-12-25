using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TranscriptPromptSpanStoreTests
{
    [Test]
    public async Task Stamp_and_tail_share_the_owned_repeatable_read_snapshot()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var reader = new AppDbContext(options);
        await using var writer = new AppDbContext(options);
        var store = new TranscriptPromptSpanStore(reader);
        var writerStore = new TranscriptPromptSpanStore(writer);
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var first = Entry(1, TranscriptKinds.UserPrompt);
        var queued = Entry(3, TranscriptKinds.QueuedUserPrompt);
        writer.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "prompt span", AgentKind = AgentKind.Grok,
            Status = SessionStatus.Running, Cwd = ".", CreatedAt = now, LastSeenAt = now,
        });
        writer.TranscriptEntries.AddRange(first, Entry(2, TranscriptKinds.QueueEnqueue));
        await writer.SaveChangesAsync();

        store.CacheIdentity.ShouldBe(writerStore.CacheIdentity);
        (await store.FindSessionKindAsync(sessionId, default)).ShouldBe(AgentKind.Grok);
        var work = new EfUnitOfWork(reader);
        await using (var transaction = await work.BeginAsync(default, System.Data.IsolationLevel.RepeatableRead))
        {
            var initial = await store.ReadStampAsync(sessionId, first.Sequence, default);
            initial.Stamp.Count.ShouldBe(1);
            initial.PrefixCount.ShouldBe(1);
            initial.AnchorId.ShouldBe(first.Id);

            writer.TranscriptEntries.Add(queued);
            await writer.SaveChangesAsync();

            (await store.ReadRowsAsync(sessionId, first.Sequence, default)).ShouldBeEmpty();
            (await store.ReadStampAsync(sessionId, null, default)).Stamp.ShouldBe(initial.Stamp);
            await transaction.CommitAsync(default);
        }

        var current = await store.ReadStampAsync(sessionId, first.Sequence, default);
        current.Stamp.Count.ShouldBe(2);
        current.Stamp.FirstId.ShouldBe(first.Id);
        current.Stamp.TopId.ShouldBe(queued.Id);
        current.PrefixCount.ShouldBe(1);
        current.AnchorId.ShouldBe(first.Id);
        (await store.ReadRowsAsync(sessionId, first.Sequence, default)).ShouldHaveSingleItem().Id.ShouldBe(queued.Id);

        TranscriptEntry Entry(long sequence, string kind) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind,
            Uuid = Guid.NewGuid().ToString("N"), Role = "user", Text = "synthetic", CreatedAt = now,
        };
    }
}
