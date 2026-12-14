using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="SessionCompactionFactsStore"/>, the pending transcript inserts read off the change tracker,
/// the tracked facts read and the facts add, against PostgreSQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9SessionCompactionFactsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Pending_inserts_are_the_sessions_added_rows_by_sequence_and_the_facts_row_is_read_tracked_and_added()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, other);
        db.TranscriptEntries.Add(Entry(session, 1));
        await db.SaveChangesAsync();

        var store = new SessionCompactionFactsStore(db);
        store.PendingTranscriptInserts(session.Id).ShouldBeEmpty();
        (await store.FindTrackedFactsAsync(session.Id, default)).ShouldBeNull();

        db.TranscriptEntries.AddRange(Entry(session, 3), Entry(other, 2), Entry(session, 2));
        store.PendingTranscriptInserts(session.Id).Select(e => e.Sequence).ShouldBe([2L, 3L]);

        store.AddFacts(new SessionCompactionFacts { AgentSessionId = session.Id, CoveredThroughSequence = 3 });
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        var facts = await store.FindTrackedFactsAsync(session.Id, default);
        facts.ShouldNotBeNull().CoveredThroughSequence.ShouldBe(3);
        db.Entry(facts).State.ShouldBe(EntityState.Unchanged);
        (await store.FindTrackedFactsAsync(other.Id, default)).ShouldBeNull();
        (await store.Reads.ReadNewestActivityAsync(session.Id, default)).ShouldBe(At.AddSeconds(3));
    }

    private static TranscriptEntry Entry(AgentSession session, long sequence) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Kind = TranscriptKinds.AssistantText, Text = "t",
        Timestamp = At.AddSeconds(sequence), CreatedAt = At,
    };
}
