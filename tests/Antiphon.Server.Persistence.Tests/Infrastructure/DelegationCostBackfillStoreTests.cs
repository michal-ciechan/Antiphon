using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="DelegationCostBackfillStore"/> against Postgres: stale tasks with a session,
/// oldest first, tracked, and committed by <c>SaveAsync</c>.
/// </summary>
[Category("Integration")]
public sealed class DelegationCostBackfillStoreTests
{
    [Test]
    public async Task Lists_stale_session_tasks_oldest_first_and_saves_their_changes()
    {
        // The stale scan is global, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var newer = Phase9Rows.Task(at.AddMinutes(1), session.Id);
        var older = Phase9Rows.Task(at, session.Id);
        await using (var db = new AppDbContext(options))
        {
            db.AgentSessions.Add(session);
            db.AgentTasks.AddRange(newer, older, Phase9Rows.Task(at, sessionId: null),
                Phase9Rows.Task(at, session.Id, pricingVersion: 2));
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new DelegationCostBackfillStore(db);
            var stale = await store.ListStaleAsync(2, CancellationToken.None);
            stale.Select(t => t.Id).ShouldBe([older.Id, newer.Id]);
            stale[0].CostPricingVersion = 2;
            stale[0].CostUsd = 1.25m;
            await store.SaveAsync(stale.ToList(), CancellationToken.None);
        }

        await using (var db = new AppDbContext(options))
        {
            var saved = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == older.Id);
            saved.CostPricingVersion.ShouldBe(2);
            saved.CostUsd.ShouldBe(1.25m);
            (await new DelegationCostBackfillStore(db).ListStaleAsync(2, CancellationToken.None))
                .Select(t => t.Id).ShouldBe([newer.Id]);
        }
    }
}
