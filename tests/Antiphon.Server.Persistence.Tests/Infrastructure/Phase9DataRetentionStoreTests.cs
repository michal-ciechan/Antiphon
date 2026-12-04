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
public sealed class Phase9DataRetentionStoreTests
{
    [Test]
    public async Task Stale_session_delete_rechecks_eligibility_and_rolls_back_the_transcript_cascade()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var ct = CancellationToken.None;
        var cutoff = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var old = cutoff.AddDays(-1);
        var id = Guid.NewGuid();
        await using var db = new AppDbContext(options);
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "retention", Cwd = "retention", Status = SessionStatus.Stopped,
            CreatedAt = old, StartedAt = old, LastSeenAt = old,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = id, Kind = TranscriptKinds.UserPrompt,
            Sequence = 1, CreatedAt = old, Text = "retention witness",
        });
        await db.SaveChangesAsync(ct);
        var work = new EfUnitOfWork(db);
        var store = new DataRetentionStore(db, work);
        (await store.ReadSessionCandidatesAsync(cutoff, [], ct)).ShouldHaveSingleItem().ShouldBe(id);
        (await store.DeleteEligibleSessionAsync(id, cutoff, [id], ct)).ShouldBe(0);

        await using (var tx = await work.BeginAsync(ct))
        {
            (await store.DeleteEligibleSessionAsync(id, cutoff, [], ct)).ShouldBe(1);
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == id, ct)).ShouldBeFalse();
            await tx.RollbackAsync(ct);
        }

        (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == id, ct)).ShouldBeTrue();
        await db.AgentSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAt, cutoff), ct);
        (await store.DeleteEligibleSessionAsync(id, cutoff, [], ct)).ShouldBe(0);
    }
}
