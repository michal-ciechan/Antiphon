using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionRunnerCatalogueStoreTests
{
    [Test]
    public async Task Occupancy_counts_keep_their_status_seat_and_runner_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var desktopWorking = Phase9Rows.Task(at, status: AgentTaskStatus.Working);
        var desktopBlank = Phase9Rows.Task(at, status: AgentTaskStatus.Dispatched);
        desktopBlank.RunnerId = "";
        var retained = Phase9Rows.Task(at, status: AgentTaskStatus.Working);
        retained.CapacityWaitRetained = true;
        var specialist = Phase9Rows.Task(at, role: AgentTaskRole.Check, status: AgentTaskStatus.Working);
        var remoteWorking = Phase9Rows.Task(at, status: AgentTaskStatus.Working);
        remoteWorking.RunnerId = "server2";
        var pending = Phase9Rows.Task(at, status: AgentTaskStatus.Queued);
        pending.RunnerId = "server2";
        pending.RemoteWorktreePath = "/work/tree";
        var pendingNoTree = Phase9Rows.Task(at, status: AgentTaskStatus.Queued);
        pendingNoTree.RunnerId = "server2";
        db.AgentTasks.AddRange(desktopWorking, desktopBlank, retained, specialist, remoteWorking, pending, pendingNoTree);
        foreach (var status in new[] { SessionStatus.Created, SessionStatus.Running, SessionStatus.Stopping, SessionStatus.Stopped })
        {
            var session = Phase9Rows.Session(AgentKind.ClaudeCode, status, at);
            session.RunnerId = "server2";
            session.RunnerStoreId = Guid.NewGuid();
            session.RunnerCwd = "/work";
            db.AgentSessions.Add(session);
        }
        db.AgentSessions.Add(Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SessionRunnerCatalogueStore(db);
        (await store.CountDesktopOccupiedAsync(default)).ShouldBe(2, "seat-holding, non-specialist, no runner");
        (await store.CountRunnerSessionsAsync("server2", default)).ShouldBe(3);
        (await store.CountRunnerPendingAsync("server2", default)).ShouldBe(1);
        (await store.CountRunnerSessionsAsync("other", default)).ShouldBe(0);
    }
}
