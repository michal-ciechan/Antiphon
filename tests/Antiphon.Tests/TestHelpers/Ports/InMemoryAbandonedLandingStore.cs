using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

internal sealed class InMemoryAbandonedLandingStore : IAbandonedLandingStore
{
    private AgentTaskLanding? _tracked;
    private AgentTaskEvent? _warning;

    public InMemoryAbandonedLandingStore()
    {
        var database = new InMemoryDatabase();
        Tasks = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        Landings = database.Table(new InMemoryRows<AgentTaskLanding>(o => o.Id), o => o.Id);
        Requests = database.Table(new InMemoryRows<AgentTaskLandRequest>(r => r.Id), r => r.Id);
        Events = database.Table(new InMemoryRows<AgentTaskEvent>(e => e.Id), e => e.Id);
        UnitOfWork = database.OpenUnitOfWork();
        UnitOfWork.Participate(Flush, Discard);
    }

    public InMemoryRows<AgentTask> Tasks { get; }
    public InMemoryRows<AgentTaskLanding> Landings { get; }
    public InMemoryRows<AgentTaskLandRequest> Requests { get; }
    public InMemoryRows<AgentTaskEvent> Events { get; }
    public InMemoryUnitOfWork UnitOfWork { get; }
    public bool FailNextSave { get; init; }
    public int Refusals { get; private set; }

    public Task<IReadOnlyList<Guid>> ListCandidatesAsync(DateTime cutoff, LandPhase[] phases, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Guid>>(Landings.Snapshot()
            .Where(o => o.Active && o.Publication == LandPublicationOutcome.Unconfirmed
                && o.RemoteConfirmedAt is null && phases.Contains(o.Phase) && o.UpdatedAt < cutoff)
            .OrderBy(o => o.UpdatedAt).ThenBy(o => o.Id).Select(o => o.Id).ToList());

    public Task<Guid?> FindTaskIdAsync(Guid operationId, CancellationToken ct) =>
        Task.FromResult(Landings.FirstOrDefault(o => o.Id == operationId)?.TaskId);

    public Task<AgentTaskLanding?> LoadTrackedAsync(Guid operationId, CancellationToken ct)
    {
        _tracked = Landings.FirstOrDefault(o => o.Id == operationId);
        return Task.FromResult(_tracked);
    }

    public Task<AbandonedLandingTask?> ReadTaskAsync(Guid taskId, CancellationToken ct)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
        return Task.FromResult(task is null ? null : new AbandonedLandingTask(task.Status, task.CurrentLandRequestId));
    }

    public Task<bool> HasPendingRequestAsync(Guid taskId, CancellationToken ct) =>
        Task.FromResult(Requests.Any(r => r.TaskId == taskId && r.IsPending));

    public Task<LandRequestState?> ReadRequestStateAsync(Guid requestId, CancellationToken ct) =>
        Task.FromResult(Requests.FirstOrDefault(r => r.Id == requestId)?.State);

    public void AddWarning(AgentTaskEvent warning) => _warning = warning;

    private void Flush()
    {
        if (_tracked is not null)
        {
            if (FailNextSave && ++Refusals == 1)
                throw new IOException("landing save failed");
            Landings.Update(_tracked);
        }
        if (_warning is not null)
            Events.Insert(_warning);
    }

    private void Discard()
    {
        _tracked = null;
        _warning = null;
    }
}
