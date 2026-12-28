using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class RemoteWorkspaceReadinessUnitTests
{
    [Test]
    public async Task C1349_CaptureRefreshesReadyHoldForLegacyPath()
    {
        const string path = "/work/mirror";
        var task = new AgentTask { Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), Attempt = 1,
            RunnerId = "remote", Status = AgentTaskStatus.Queued, RemotePrepFailures = 2, DispatchNotBeforeAt = DateTime.UtcNow };
        var database = new InMemoryDatabase();
        var tasks = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        var events = database.Table(new InMemoryRows<AgentTaskEvent>(e => e.Id), e => e.Id);
        tasks.Insert(task);
        var held = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Held,
            At = DateTime.UtcNow.AddMinutes(1), Detail = DispatchHoldDetails.RemoteMirrorRequestedPrefix };
        events.Insert(held);
        var work = database.OpenUnitOfWork();
        var store = new ReadinessStore(work, tasks, events);
        var readiness = new RemoteWorkspaceReadiness(store, work);
        var bus = new ReadinessBus();

        (await readiness.RecordPathAsync(task.Id, task.Attempt, task.RunnerId, path, default)).ShouldBeTrue();
        work.InTransaction.ShouldBeFalse();
        var ready = tasks.Snapshot().Single();
        ready.RemoteWorktreePath.ShouldBe(path);
        ready.RemotePrepFailures.ShouldBe(0);
        ready.DispatchNotBeforeAt.ShouldBeNull();
        var history = events.Snapshot();
        history.Count(e => RemoteWorkspaceReadiness.IsInFlight(e.Detail)).ShouldBe(1);
        var recorded = history.Single(e => e.Detail == RemoteWorkspaceReadiness.ReadyHold);
        recorded.At.ShouldBe(held.At.AddTicks(10));

        await readiness.PublishAsync(task.Id, task.Attempt, task.RunnerId, bus, NullLogger.Instance, default);
        bus.Events.ShouldBe(["AgentTaskChanged"]);
    }

    private sealed class ReadinessStore : IRemoteWorkspaceReadinessStore
    {
        private readonly InMemoryRowLocks _locks;
        private readonly InMemoryRows<AgentTask> _tasks;
        private readonly InMemoryRows<AgentTaskEvent> _events;
        private AgentTaskEvent? _pending;

        public ReadinessStore(InMemoryUnitOfWork work, InMemoryRows<AgentTask> tasks, InMemoryRows<AgentTaskEvent> events)
        {
            _locks = new(work);
            _tasks = tasks;
            _events = events;
            work.Participate(() =>
            {
                if (_pending is not null) _events.Insert(_pending);
                _pending = null;
            }, () => _pending = null);
        }

        public async Task<AgentTask?> ReadLockedTaskAsync(Guid taskId, CancellationToken ct) =>
            await _locks.LockAsync<AgentTask>(taskId, ct) ? _tasks.FirstOrDefault(t => t.Id == taskId) : null;

        public Task<AgentTaskEvent?> ReadLatestSlotLeaseAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(_events.Snapshot().Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.WorkspaceSlotLeased)
                .OrderByDescending(e => e.At).FirstOrDefault());

        public Task RecordPathAsync(Guid taskId, int attempt, string? runnerId, string path, bool replaceCheckout,
            string? slotId, int? slotGeneration, CancellationToken ct)
        {
            _tasks.UpdateWhere(t => t.Id == taskId && t.Attempt == attempt && t.RunnerId == runnerId, t =>
            {
                if (replaceCheckout) t.WorktreePath = path;
                t.RemoteWorktreePath = path;
                t.RemoteWorkspaceSlotId = slotId ?? t.RemoteWorkspaceSlotId;
                t.RemoteWorkspaceSlotGeneration = slotGeneration ?? t.RemoteWorkspaceSlotGeneration;
                if (slotId is not null) t.RemoteWorkspaceSlotReleasedAt = null;
                t.RemotePrepFailures = 0;
                t.DispatchNotBeforeAt = null;
            });
            return Task.CompletedTask;
        }

        public Task<AgentTaskEvent?> ReadLatestDispatchEventAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(_events.Snapshot().Where(e => e.AgentTaskId == taskId
                && e.Type is AgentTaskEventType.Held or AgentTaskEventType.Dispatched)
                .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).FirstOrDefault());

        public void AddEvent(AgentTaskEvent entry) => _pending = entry;

        public Task<ReadyWorkspaceTask?> ReadReadyTaskAsync(Guid taskId, int attempt, string? runnerId, CancellationToken ct)
        {
            var task = _tasks.FirstOrDefault(t => t.Id == taskId && t.Attempt == attempt && t.RunnerId == runnerId
                && t.Status == AgentTaskStatus.Queued && !string.IsNullOrEmpty(t.RemoteWorktreePath));
            return Task.FromResult(task is null ? null : new ReadyWorkspaceTask(task.Id, task.RootTaskId));
        }
    }

    private sealed class ReadinessBus : IEventBus
    {
        public List<string> Events { get; } = [];

        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
        {
            Events.Add(eventName);
            return Task.CompletedTask;
        }

        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
