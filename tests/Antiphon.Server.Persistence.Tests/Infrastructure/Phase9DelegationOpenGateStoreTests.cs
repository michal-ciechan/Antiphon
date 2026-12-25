using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DelegationOpenGateStoreTests
{
    [Test]
    public async Task Open_bucket_and_uncleared_findings_follow_the_persisted_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var queued = Phase9Rows.Task(now, role: AgentTaskRole.Code, status: AgentTaskStatus.Queued);
        var closed = Phase9Rows.Task(now, role: AgentTaskRole.Code, status: AgentTaskStatus.Succeeded);
        var specialist = Phase9Rows.Task(now, role: AgentTaskRole.Check, status: AgentTaskStatus.Working);
        db.AgentTasks.AddRange(queued, closed, specialist);
        db.WorktreeHealthFindings.AddRange(
            new WorktreeHealthFinding { Id = Guid.NewGuid(), TaskId = queued.Id, Detail = "open", FirstSeenAt = now, LastSeenAt = now },
            new WorktreeHealthFinding { Id = Guid.NewGuid(), TaskId = closed.Id, Detail = "cleared", FirstSeenAt = now, LastSeenAt = now, ClearedAt = now });
        await db.SaveChangesAsync();

        var store = new DelegationOpenGateStore(db);
        (await store.ReadOpenAsync(null, default)).ShouldHaveSingleItem().Id.ShouldBe(queued.Id);
        (await store.ReadOpenAsync(Guid.NewGuid(), default)).ShouldBeEmpty();
        (await store.ReadPopulationAsync(default)).Select(row => row.Id).ShouldBe([queued.Id, closed.Id, specialist.Id], ignoreOrder: true);
        (await store.ReadFindingsAsync([queued.Id, closed.Id], default)).ShouldHaveSingleItem().Detail.ShouldBe("open");
    }
}
