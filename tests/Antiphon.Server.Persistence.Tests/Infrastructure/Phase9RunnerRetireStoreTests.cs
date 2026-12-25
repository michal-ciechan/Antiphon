using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunnerRetireStoreTests
{
    [Test]
    public async Task Retire_reads_find_retiring_rows_bound_sessions_and_queued_tasks_and_one_save_writes_them()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = DateTime.UnixEpoch.AddDays(1);
        var running = Session(at, "server2", SessionStatus.Running);
        var stopped = Session(at, "server2", SessionStatus.Stopped);
        var queued = Phase9Rows.Task(at, status: AgentTaskStatus.Queued);
        queued.RunnerId = "server2";
        var claimed = Phase9Rows.Task(at, sessionId: running.Id, status: AgentTaskStatus.Queued);
        claimed.RunnerId = "server2";
        await using (var seed = new AppDbContext(options))
        {
            seed.SessionRunnerStates.AddRange(
                new SessionRunnerState { RunnerId = "server2", Draining = true, RetireWhenIdle = true, UpdatedAt = at },
                new SessionRunnerState { RunnerId = "keep", Draining = true, RetireWhenIdle = false, UpdatedAt = at },
                new SessionRunnerState { RunnerId = "gone", Draining = true, RetireWhenIdle = true, RetiredAt = at, UpdatedAt = at });
            seed.AgentSessions.AddRange(running, stopped);
            seed.AgentTasks.AddRange(queued, claimed);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new RunnerRetireStore(db);
        var retiring = (await store.ListRetiringAsync(default)).ShouldHaveSingleItem();
        retiring.RunnerId.ShouldBe("server2");
        db.Entry(retiring).State.ShouldBe(EntityState.Unchanged, "the drain rows are tracked");
        (await store.HasBoundSessionAsync("server2", default)).ShouldBeTrue();
        (await store.HasBoundSessionAsync("other", default)).ShouldBeFalse();
        (await store.ListQueuedUnboundTaskIdsAsync("server2", default)).ShouldBe([queued.Id]);
        (await store.FindStateAsync("keep", default)).ShouldNotBeNull();
        var bound = (await store.ListBoundSessionsAsync("server2", default)).ShouldHaveSingleItem();
        bound.Id.ShouldBe(running.Id);

        bound.Status = SessionStatus.Failed;
        retiring.RetireReason = "forced:test";
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = running.Id, Kind = AgentIncidentKind.RunnerForceRetired,
            Severity = AlertSeverity.Warning, Message = "retired", CreatedAt = at,
        });
        await new EfUnitOfWork(db).SaveAsync(default);

        await using var verify = new AppDbContext(options);
        (await verify.AgentSessions.SingleAsync(s => s.Id == running.Id)).Status.ShouldBe(SessionStatus.Failed);
        (await verify.SessionRunnerStates.SingleAsync(s => s.RunnerId == "server2")).RetireReason.ShouldBe("forced:test");
        (await verify.AgentIncidents.CountAsync(i => i.SessionId == running.Id)).ShouldBe(1);
    }

    private static AgentSession Session(DateTime at, string runnerId, SessionStatus status)
    {
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, status, at);
        session.RunnerId = runnerId;
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/work";
        return session;
    }
}
