using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the session store's row lock and the Starting-to-Running stamp.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentSessionStoreTests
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
        var heldStore = new AgentSessionStore(held);
        await using var first = await heldStore.BeginAsync(CancellationToken.None);
        await heldStore.LockSessionForUpdateAsync(session.Id, CancellationToken.None);
        var rowWait = new AgentSessionStore(waiting).LockSessionForUpdateAsync(session.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT * FOR UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        await rowWait;
    }

    [Test]
    public async Task MarkStartingSessionRunning_updates_only_a_starting_row_of_that_generation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, At);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            await seed.SaveChangesAsync();
        }

        var runningAt = At.AddMinutes(1);
        await using (var db = new AppDbContext(options))
        {
            var store = new AgentSessionStore(db);
            (await store.MarkStartingSessionRunningAsync(session.Id, At, runningAt, CancellationToken.None)).ShouldBe(1);
            (await store.MarkStartingSessionRunningAsync(session.Id, At, runningAt.AddMinutes(1), CancellationToken.None)).ShouldBe(0);
        }

        await using var verify = new AppDbContext(options);
        var row = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
        row.Status.ShouldBe(SessionStatus.Running);
        row.LastSeenAt.ShouldBe(runningAt);
    }

    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
}
