using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RecoveryAndSupervisionStoreTests
{
    [Test]
    public async Task Park_claim_paces_only_the_due_revision_and_rolls_back_with_the_task_lock()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var task = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        var park = new AgentTaskPark
        {
            Id = Guid.NewGuid(), TaskId = task.Id, Attempt = 1, BlockEventId = Guid.NewGuid(),
            CreatedAt = now, UpdatedAt = now, BlockedAt = now, SyncState = AgentTaskParkSyncState.Pending,
            SyncNextAttemptAt = now, Revision = 2,
        };
        db.AddRange(task, park);
        await db.SaveChangesAsync();
        var store = new BlockedTaskSyncRecoveryStore(db);
        (await store.ListDueIdsAsync(now, default)).ShouldBe([park.Id]);

        await using (var tx = await new EfUnitOfWork(db).BeginAsync(default))
        {
            (await new EfRowLocks(db).LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
            (await store.ClaimAsync(park.Id, 1, 1, now.AddMinutes(1), now, default)).ShouldBe(0);
            (await store.ClaimAsync(park.Id, 2, 1, now.AddMinutes(1), now, default)).ShouldBe(1);
            var claimed = await store.ReadParkAsync(park.Id, default);
            claimed.Revision.ShouldBe(3);
            claimed.SyncAttempts.ShouldBe(1);
            (await store.ListDueIdsAsync(now, default)).ShouldBeEmpty();
            await tx.RollbackAsync(default);
        }

        (await store.ReadParkAsync(park.Id, default)).Revision.ShouldBe(2);
        (await store.ListDueIdsAsync(now, default)).ShouldBe([park.Id]);
    }

    [Test]
    public async Task Supervision_store_reads_the_persisted_session_and_reloads_tracked_state()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var agent = new Agent { Id = Guid.NewGuid(), Name = "supervision owner" };
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, now);
        agent.PersistentSessionId = session.Id.ToString("D");
        db.AddRange(agent, session);
        await db.SaveChangesAsync();
        var store = new HerdrSupervisionStateStore(db);
        var state = await store.LoadOrAddStateAsync(agent.Id, default);
        state.HerdrConsecutiveFailures = 1;
        await db.SaveChangesAsync();
        (await store.FindAgentAsync(agent.Id, default))!.PersistentSessionId.ShouldBe(session.Id.ToString("D"));

        await using var other = new AppDbContext(options);
        await other.AgentSupervisionStates.Where(s => s.AgentId == agent.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(row => row.HerdrConsecutiveFailures, 3));
        await other.AgentSessions.Where(s => s.Id == session.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(row => row.StartedAt, now.AddMinutes(1)));

        (await store.LoadOrAddStateAsync(agent.Id, default)).HerdrConsecutiveFailures.ShouldBe(3);
        (await store.FindSessionAsync(session.Id, default))!.StartedAt.ShouldBe(now.AddMinutes(1));
    }
}
