using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="FailedTaskSessionOwnership.CurrentOwnersAsync"/> over an in-memory
/// <see cref="IFailedTaskSessionOwnershipStore"/> (CARD-1729 Phase 9): no session reads nothing, the agent read takes the
/// distinct agents of the session tasks and is skipped when there are none, and the rows reach the ownership rule
/// unchanged. Phase9FailedTaskSessionOwnershipStoreTests covers the two reads on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class FailedTaskSessionOwnershipUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task No_session_reads_nothing_and_agentless_tasks_skip_the_agent_read()
    {
        var store = new FakeStore();
        (await FailedTaskSessionOwnership.CurrentOwnersAsync(store, Sessions(), default)).ShouldBeEmpty();
        store.Calls.ShouldBeEmpty();

        var session = Guid.NewGuid();
        var failed = Row(null, session, AgentTaskStatus.Failed, At);
        store.OnSessions.Add(failed);
        var owners = await FailedTaskSessionOwnership.CurrentOwnersAsync(store, Sessions(session), default);

        store.Calls.ShouldBe(["sessions"]);
        store.SessionArgs.Single().ShouldBe([session]);
        owners[session].Id.ShouldBe(failed.Id);
    }

    [Test]
    public async Task The_agent_read_takes_distinct_agents_and_a_later_agent_task_releases_the_hold()
    {
        var store = new FakeStore();
        var agent = Guid.NewGuid();
        var held = Guid.NewGuid();
        var released = Guid.NewGuid();
        var heldFailed = Row(agent, held, AgentTaskStatus.Failed, At);
        var releasedFailed = Row(agent, released, AgentTaskStatus.Failed, At.AddMinutes(-5));
        store.OnSessions.AddRange([heldFailed, releasedFailed]);
        store.OnAgents.AddRange([heldFailed, releasedFailed]);

        var owners = await FailedTaskSessionOwnership.CurrentOwnersAsync(store, Sessions(held, released), default);

        store.Calls.ShouldBe(["sessions", "agents"]);
        store.AgentArgs.Single().ShouldBe([agent]);
        owners.Keys.ShouldBe([held]);
        owners[held].ShouldBe(new FailedTaskSessionOwnership.Binding(heldFailed.Id, agent, held,
            AgentTaskStatus.Failed, heldFailed.CreatedAt, heldFailed.DispatchedAt));
    }

    private static Dictionary<Guid, (SessionStatus Status, DateTime StartedAt)> Sessions(params Guid[] ids) =>
        ids.ToDictionary(id => id, _ => (SessionStatus.Running, At.AddHours(-1)));

    private static FailedTaskBindingRow Row(Guid? agent, Guid session, AgentTaskStatus status, DateTime created) =>
        new(Guid.NewGuid(), agent, session, status, created, created.AddSeconds(1));

    private sealed class FakeStore : IFailedTaskSessionOwnershipStore
    {
        public List<FailedTaskBindingRow> OnSessions { get; } = [];
        public List<FailedTaskBindingRow> OnAgents { get; } = [];
        public List<string> Calls { get; } = [];
        public List<List<Guid>> SessionArgs { get; } = [];
        public List<List<Guid>> AgentArgs { get; } = [];

        public Task<List<FailedTaskBindingRow>> ListTasksOnSessionsAsync(List<Guid> sessionIds, CancellationToken ct)
        {
            Calls.Add("sessions");
            SessionArgs.Add(sessionIds.ToList());
            return Task.FromResult(OnSessions.Where(r => r.SessionId is Guid id && sessionIds.Contains(id)).ToList());
        }

        public Task<List<FailedTaskBindingRow>> ListTasksOnAgentsAsync(List<Guid> agentIds, CancellationToken ct)
        {
            Calls.Add("agents");
            AgentArgs.Add(agentIds.ToList());
            return Task.FromResult(OnAgents.Where(r => r.AgentId is Guid id && agentIds.Contains(id)).ToList());
        }
    }
}
