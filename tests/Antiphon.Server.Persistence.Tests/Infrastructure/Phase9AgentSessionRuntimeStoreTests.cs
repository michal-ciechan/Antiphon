using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the session runtime store's row lock and the activity statement.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentSessionRuntimeStoreTests
{
    [Test]
    public async Task Session_row_lock_waits_for_the_holder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new AgentSessionRuntimeStore(held);
        var first = await new EfUnitOfWork(held).BeginAsync(CancellationToken.None, joinExisting: false);
        (await heldStore.LockSessionForUpdateAsync(session.Id, CancellationToken.None))!.Id.ShouldBe(session.Id);
        var rowWait = new AgentSessionRuntimeStore(waiting).LockSessionForUpdateAsync(session.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT * FOR UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        (await rowWait)!.Id.ShouldBe(session.Id);
        await first.DisposeAsync();
    }

    [Test]
    public async Task RecordActivity_touches_the_highest_open_streaming_attempt_and_the_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var now = At.AddMinutes(5);
        Guid lowerId, openId, completedId, sessionId;
        await using (var seed = new AppDbContext(options))
        {
            var (_, cardId) = await Phase9Rows.BoardWithCardAsync(seed, "CARD-1729");
            var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
            seed.AgentSessions.Add(session);
            var lower = Attempt(cardId, session.Id, 1, RunPhase.StreamingTurn, At, null);
            var open = Attempt(cardId, session.Id, 3, RunPhase.StreamingTurn, At, null);
            var completed = Attempt(cardId, session.Id, 4, RunPhase.StreamingTurn, At, At.AddMinutes(1));
            var waiting = Attempt(cardId, session.Id, 2, RunPhase.AwaitingInput, At, null);
            seed.RunAttempts.AddRange(lower, open, completed, waiting);
            await seed.SaveChangesAsync();
            lowerId = lower.Id;
            openId = open.Id;
            completedId = completed.Id;
            sessionId = session.Id;
        }

        await using (var db = new AppDbContext(options))
            await new AgentSessionRuntimeStore(db).RecordActivityAsync(sessionId, now);

        await using var verify = new AppDbContext(options);
        var rows = await verify.RunAttempts.AsNoTracking().ToListAsync();
        rows.Single(a => a.Id == openId).LastEventAt.ShouldBe(now);
        rows.Single(a => a.Id == lowerId).LastEventAt.ShouldBe(At);
        rows.Single(a => a.Id == completedId).LastEventAt.ShouldBe(At);
        (await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).LastSeenAt.ShouldBe(now);
    }

    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

    private static RunAttempt Attempt(
        Guid cardId, Guid sessionId, int number, RunPhase phase, DateTime at, DateTime? completed) => new()
    {
        Id = Guid.NewGuid(),
        CardId = cardId,
        AgentSessionId = sessionId,
        AttemptNumber = number,
        Phase = phase,
        CreatedAt = at,
        StartedAt = at,
        LastEventAt = at,
        PhaseStartedAt = at,
        CompletedAt = completed,
        Prompt = "p",
    };
}
