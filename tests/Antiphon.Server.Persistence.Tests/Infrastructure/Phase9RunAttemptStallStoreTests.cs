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

    /// <summary>CARD-2785: a prompt that may have been typed is not typed again by the scan, but a launch without its work still ends.</summary>
    [Test]
    public async Task C2785_Only_a_prompt_never_typed_is_listed_and_every_unsent_one_stalls()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var cutoff = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var number = 0;
        (Guid Attempt, Guid Session) Launch(QueuedMessageStatus status, int attempts = 0, DeliveryVerdict? verdict = null,
            SessionStatus sessionStatus = SessionStatus.Running, RunPhase phase = RunPhase.AwaitingInput,
            string? transcriptKind = null, DateTime transcriptAt = default)
        {
            var session = Phase9Rows.Session(AgentKind.ClaudeCode, sessionStatus, cutoff.AddHours(-1));
            db.AgentSessions.Add(session);
            var at = cutoff.AddMinutes(-20 + ++number);
            var attempt = new RunAttempt
            {
                Id = Guid.NewGuid(), CardId = cardId, AgentSessionId = session.Id, AttemptNumber = number, Phase = phase,
                CreatedAt = at, StartedAt = at, LastEventAt = at, PhaseStartedAt = at, Prompt = "p",
            };
            db.RunAttempts.Add(attempt);
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Body = "p", Status = status, Sequence = 1,
                Origin = QueuedMessageOrigin.System, CreatedAt = at, DeliveryAttempts = attempts, DeliveryVerdict = verdict,
                LastDeliveryStartedAt = attempts > 0 ? at : null, DeferredFromRunAttemptId = attempt.Id,
            });
            if (transcriptKind is not null)
                db.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Kind = transcriptKind, Uuid = $"c2785-{Guid.NewGuid():N}",
                    Text = "/status", Timestamp = transcriptAt, CreatedAt = transcriptAt,
                });
            return (attempt.Id, session.Id);
        }

        var unsent = Launch(QueuedMessageStatus.Pending);
        var noEvidence = Launch(QueuedMessageStatus.Pending, attempts: 1, DeliveryVerdict.NoComposerEvidence);
        var refusedThrice = Launch(QueuedMessageStatus.Pending, attempts: 3);
        Launch(QueuedMessageStatus.Sent, attempts: 1);
        Launch(QueuedMessageStatus.Sent, attempts: 1, DeliveryVerdict.Delivered);
        Launch(QueuedMessageStatus.Pending, sessionStatus: SessionStatus.Failed, phase: RunPhase.Failed);
        // A person is at the terminal: a slash command within the window, by either record. One before it does not count.
        Launch(QueuedMessageStatus.Pending, attempts: 1, transcriptKind: TranscriptKinds.UserPrompt, transcriptAt: cutoff.AddSeconds(1));
        Launch(QueuedMessageStatus.Pending, attempts: 1, transcriptKind: TranscriptKinds.QueuedUserPrompt, transcriptAt: cutoff.AddSeconds(1));
        var typedLongAgo = Launch(QueuedMessageStatus.Pending, attempts: 1, transcriptKind: TranscriptKinds.UserPrompt, transcriptAt: cutoff.AddSeconds(-1));
        var agentSpoke = Launch(QueuedMessageStatus.Pending, attempts: 1, transcriptKind: TranscriptKinds.AssistantText, transcriptAt: cutoff.AddSeconds(1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new RunAttemptStallStore(db);

        (await store.ListSessionsAwaitingOwnPromptAsync(default)).ShouldBe([unsent.Session]);
        (await store.LoadStalledAsync(cutoff, default)).Select(a => a.Id)
            .ShouldBe([unsent.Attempt, noEvidence.Attempt, refusedThrice.Attempt, typedLongAgo.Attempt, agentSpoke.Attempt]);
    }
}
