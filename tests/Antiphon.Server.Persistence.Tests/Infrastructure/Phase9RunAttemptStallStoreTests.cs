using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunAttemptStallStoreTests
{
    [Test]
    public async Task LoadStalled_reads_open_streaming_turns_older_than_the_cutoff_oldest_first_tracked_with_their_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var cutoff = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, cutoff.AddHours(-1));
        db.AgentSessions.Add(session);
        RunAttempt Attempt(int number, RunPhase phase, DateTime lastEvent, DateTime? completed = null, Guid? sessionId = null)
        {
            var attempt = new RunAttempt
            {
                Id = Guid.NewGuid(), CardId = cardId, AgentSessionId = sessionId, AttemptNumber = number, Phase = phase,
                CreatedAt = lastEvent, StartedAt = lastEvent, LastEventAt = lastEvent, PhaseStartedAt = lastEvent,
                CompletedAt = completed, Prompt = "p",
            };
            db.RunAttempts.Add(attempt);
            return attempt;
        }

        var newer = Attempt(1, RunPhase.StreamingTurn, cutoff.AddMinutes(-1), sessionId: session.Id);
        var older = Attempt(2, RunPhase.StreamingTurn, cutoff.AddMinutes(-9));
        Attempt(3, RunPhase.StreamingTurn, cutoff); // not before the cutoff
        Attempt(4, RunPhase.StreamingTurn, cutoff.AddMinutes(-20), completed: cutoff.AddMinutes(-19));
        Attempt(5, RunPhase.AwaitingInput, cutoff.AddMinutes(-30));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await new RunAttemptStallStore(db).LoadStalledAsync(cutoff, default);

        rows.Select(a => a.Id).ShouldBe([older.Id, newer.Id]);
        rows[0].AgentSession.ShouldBeNull();
        rows[1].AgentSession!.Id.ShouldBe(session.Id);
        db.Entry(rows[1]).State.ShouldBe(EntityState.Unchanged);
        db.Entry(rows[1].AgentSession!).State.ShouldBe(EntityState.Unchanged);
    }
}
