using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HostStatsCountersStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Open_tasks_project_their_counter_row_with_land_and_pending_mirror_flags()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var mirror = Phase9Rows.Task(At, role: AgentTaskRole.Code, status: AgentTaskStatus.Dispatched);
        mirror.Workspace = WorkspaceMode.Worktree;
        mirror.RunnerId = "server2";
        var shared = Phase9Rows.Task(At, role: AgentTaskRole.Review, status: AgentTaskStatus.Dispatched);
        var landing = Phase9Rows.Task(At, role: AgentTaskRole.Code, status: AgentTaskStatus.Working);
        landing.LandRequestedAt = At;
        landing.CapacityWaitRetained = true;
        var queued = Phase9Rows.Task(At, status: AgentTaskStatus.Queued);
        var blocked = Phase9Rows.Task(At, status: AgentTaskStatus.Blocked);
        db.AgentTasks.AddRange(mirror, shared, landing, queued, blocked,
            Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded), Phase9Rows.Task(At, status: AgentTaskStatus.Failed),
            Phase9Rows.Task(At, status: AgentTaskStatus.Canceled));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await new HostStatsCountersStore(db).ListOpenTaskRowsAsync(default);

        rows.Count.ShouldBe(5);
        rows.Count(r => r.PendingMirror).ShouldBe(1);
        rows.Single(r => r.PendingMirror).RunnerId.ShouldBe("server2");
        rows.Single(r => r.HasLand).CapacityWaitRetained.ShouldBeTrue();
        rows.Select(r => r.Status).Order().ShouldBe(new[]
        {
            AgentTaskStatus.Dispatched, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Queued,
            AgentTaskStatus.Blocked,
        }.Order());
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
