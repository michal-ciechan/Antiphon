using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="RefProtectionReader"/> against Postgres, on a few of its clauses (a live task,
/// an open sync debt, an interrupted landing, and a terminal task with none). The full clause matrix stays in
/// LandRefRetentionTests.C1432_protection_rule_rows, which now runs against this reader.
/// </summary>
[Category("Integration")]
public sealed class RefProtectionReaderTests
{
    [Test]
    public async Task Protects_live_tasks_open_debts_and_interrupted_landings_only()
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var now = DateTime.UtcNow;
        var live = Phase9Rows.Task(now, status: AgentTaskStatus.Working);
        var indebted = Phase9Rows.Task(now);
        var landing = Phase9Rows.Task(now);
        var done = Phase9Rows.Task(now);
        db.AgentTasks.AddRange(live, indebted, landing, done);
        await db.SaveChangesAsync();
        db.AgentTaskSyncDebts.Add(Phase9Rows.Debt(indebted.Id, AgentTaskSyncDebtState.Pending));
        db.AgentTaskLandings.Add(Phase9Rows.Landing(landing.Id, LandPhase.PushStarted, now));
        await db.SaveChangesAsync();

        var ids = new[] { live.Id, indebted.Id, landing.Id, done.Id, Guid.NewGuid() };
        var protectedIds = await new RefProtectionReader(db).ProtectedTaskIdsAsync(ids, CancellationToken.None);

        protectedIds.Order().ToArray().ShouldBe(new[] { live.Id, indebted.Id, landing.Id }.Order().ToArray());
    }
}
