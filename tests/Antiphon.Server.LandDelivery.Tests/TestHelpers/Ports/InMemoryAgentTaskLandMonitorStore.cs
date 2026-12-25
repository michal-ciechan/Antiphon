using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer monitor fixture. Reload after the lock is a no-op because there are no competing contexts.</summary>
internal sealed class InMemoryAgentTaskLandMonitorStore : IAgentTaskLandMonitorStore
{
    private readonly Dictionary<Guid, AgentTaskLandRequest> _requests = [];
    private readonly Dictionary<Guid, AgentTaskLandNotification> _outcomes = [];
    private readonly List<(AgentTaskEvent Source, AgentTaskLandNotification Notification)> _aged = [];

    private readonly InMemoryRows<AgentTask> _tasks;
    private readonly InMemoryRows<AgentTaskLanding> _operations;
    private readonly InMemoryRows<AgentTaskLandRequest> _requestRows;

    public InMemoryRows<AgentTaskEvent> Events { get; }
    public InMemoryRows<AgentTaskLandNotification> Notifications { get; }
    public InMemoryUnitOfWork UnitOfWork { get; }
    public IRowLocks RowLocks { get; }

    public InMemoryAgentTaskLandMonitorStore(AgentTask task, AgentTaskLanding operation, AgentTaskLandRequest request,
        AgentTaskEvent? source, AgentTaskLandNotification? outcome)
    {
        var database = new InMemoryDatabase();
        _tasks = database.Table(new InMemoryRows<AgentTask>(r => r.Id), r => r.Id);
        _operations = database.Table(new InMemoryRows<AgentTaskLanding>(r => r.Id), r => r.Id);
        _requestRows = database.Table(new InMemoryRows<AgentTaskLandRequest>(r => r.Id), r => r.Id);
        Events = database.Table(new InMemoryRows<AgentTaskEvent>(r => r.Id), r => r.Id);
        Notifications = database.Table(new InMemoryRows<AgentTaskLandNotification>(r => r.Id), r => r.Id);
        _tasks.Insert(task);
        _operations.Insert(operation);
        _requestRows.Insert(request);
        if (source is not null)
            Events.Insert(source);
        if (outcome is not null)
            Notifications.Insert(outcome);
        UnitOfWork = database.OpenUnitOfWork();
        UnitOfWork.Participate(Flush, Discard);
        RowLocks = new InMemoryRowLocks(UnitOfWork);
    }

    public Task<List<Guid>> ListPendingRequestIdsAsync(CancellationToken ct) =>
        Task.FromResult(_requestRows.Snapshot().Where(r => r.IsPending).Select(r => r.Id).ToList());

    public Task<AgentTaskLandRequest> LoadRequestAsync(Guid? id, CancellationToken ct) =>
        Task.FromResult(Track(_requests, _requestRows, id ?? throw new InvalidOperationException("No matching request."), r => r.Id));

    public Task ReloadRequestAsync(AgentTaskLandRequest request, CancellationToken ct) => Task.CompletedTask;

    public Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_tasks.Snapshot().Single(r => r.Id == id));

    public Task<AgentTaskLanding> ReadOperationAsync(Guid id, Guid taskId, CancellationToken ct) =>
        Task.FromResult(_operations.Snapshot().Single(r => r.Id == id && r.TaskId == taskId));

    public Task<List<LandMonitorOutcome>> ListUnconfirmedOutcomesAsync(CancellationToken ct) =>
        Task.FromResult(Notifications.Snapshot().Where(n => !n.IsLegacy && n.Kind == LandNotificationKind.Outcome
            && n.ConfirmedAt == null && n.State != LandNotificationState.NotRequired && n.ErrorAt == null)
            .Select(n => new LandMonitorOutcome(n.Id, n.TaskId)).ToList());

    public Task<AgentTaskLandNotification> LoadOutcomeAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Track(_outcomes, Notifications, id, r => r.Id));

    public Task ReloadOutcomeAsync(AgentTaskLandNotification outcome, CancellationToken ct) => Task.CompletedTask;

    public Task<AgentTaskEvent> ReadEventAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Events.Snapshot().Single(r => r.Id == id));

    public Task<Guid> ReadRootIdAsync(Guid taskId, CancellationToken ct) =>
        Task.FromResult(_tasks.Snapshot().Single(r => r.Id == taskId).RootTaskId);

    public Task<AgentTaskLandRequest?> FindRequestAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_requestRows.FirstOrDefault(r => r.Id == id));

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_tasks.FirstOrDefault(r => r.Id == id));

    public void AddAgedNotification(AgentTaskEvent source, AgentTaskLandNotification notification) =>
        _aged.Add((source, notification));

    private void Flush()
    {
        foreach (var request in _requests.Values)
            _requestRows.Update(request);
        foreach (var outcome in _outcomes.Values)
            Notifications.Update(outcome);
        foreach (var (source, notification) in _aged)
        {
            Events.Insert(source);
            Notifications.Insert(notification);
        }
        Discard();
    }

    private void Discard()
    {
        _requests.Clear();
        _outcomes.Clear();
        _aged.Clear();
    }

    private static T Track<T>(Dictionary<Guid, T> tracked, InMemoryRows<T> rows, Guid id, Func<T, Guid> key)
        where T : class
    {
        if (!tracked.TryGetValue(id, out var row))
        {
            row = rows.Snapshot().Single(r => key(r) == id);
            tracked.Add(id, row);
        }
        return row;
    }
}
