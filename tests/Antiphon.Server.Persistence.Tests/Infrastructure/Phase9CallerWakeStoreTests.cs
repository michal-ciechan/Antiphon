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
public sealed class Phase9CallerWakeStoreTests
{
    [Test]
    public async Task Reminder_claim_requires_the_current_revision_and_transcript_boundary()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var previous = now.AddHours(-1);
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        const string noteHeader = "Test reminder";

        db.AddRange(
            new Agent { Id = agentId, Name = "Wake store", Slug = "wake-store", CreatedAt = previous, UpdatedAt = previous },
            new AgentSession
            {
                Id = sessionId, StandingAgentId = agentId, Status = SessionStatus.Running,
                StartedAt = previous, CreatedAt = previous, LastSeenAt = previous,
            },
            new SessionQueuedMessage
            {
                Id = messageId, AgentSessionId = sessionId, Sequence = 1, Body = "Reminder", NoteHeader = noteHeader,
                Origin = QueuedMessageOrigin.System, Status = QueuedMessageStatus.Pending, WithholdCount = 1,
                CreatedAt = previous,
            },
            new KeepSixOrchestrator
            {
                AgentId = agentId, Enabled = true, Revision = 2, LastReminderEnqueuedAt = previous,
                OutstandingMessageId = messageId, UpdatedAt = previous,
            },
            new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = 2, Kind = TranscriptKinds.TurnEnd, CreatedAt = previous,
            });
        await db.SaveChangesAsync();

        var store = new CallerWakeStore(db);
        var cutoff = now.AddMinutes(-15);
        var row = await store.FindReminderAsync(agentId, sessionId, now, cutoff, noteHeader, default);
        row.ShouldNotBeNull();
        (await store.LastSequenceAsync(sessionId, default)).ShouldBe(2);
        (await store.HasTurnEndAsync(sessionId, previous, default)).ShouldBeTrue();
        await using (var transaction = await new EfUnitOfWork(db).BeginAsync(default, joinExisting: false))
        {
            (await store.ClaimReminderAsync(agentId, sessionId, now, cutoff, noteHeader, messageId, row.Revision - 1, 2, default)).ShouldBe(0);
            (await store.ClaimReminderAsync(agentId, sessionId, now, cutoff, noteHeader, messageId, row.Revision, 1, default)).ShouldBe(0);
            (await store.ClaimReminderAsync(agentId, sessionId, now, cutoff, noteHeader, messageId, row.Revision, 2, default)).ShouldBe(1);
            await transaction.RollbackAsync(default);
        }

        (await db.KeepSixOrchestrators.AsNoTracking().SingleAsync()).LastReminderEnqueuedAt.ShouldBe(previous);
    }
}
