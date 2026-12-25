using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>The specialist runner's store over in-memory rows: one seat, and a run that appears only on commit.</summary>
internal sealed class InMemorySpecialistTaskStore : ISpecialistTaskStore
{
    private AgentTask? _pending;

    public InMemorySpecialistTaskStore(InMemoryUnitOfWork unitOfWork, Agent seat)
    {
        Seat = seat;
        Tasks = unitOfWork.Database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        unitOfWork.Participate(() =>
        {
            if (_pending is { } task) Tasks.Insert(task);
            _pending = null;
        }, () => _pending = null);
    }

    public Agent Seat { get; }

    public InMemoryRows<AgentTask> Tasks { get; }

    public Task<Agent?> FindAgentBySlugAsync(string slug, CancellationToken ct) =>
        Task.FromResult<Agent?>(slug == Seat.Slug ? Seat : null);

    public Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct) =>
        Task.FromResult<Agent?>(id == Seat.Id ? Seat : null);

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Tasks.FirstOrDefault(t => t.Id == id));

    public Task<int> CountPendingAsync(Guid agentId, AgentTaskRole role, CancellationToken ct) =>
        Task.FromResult(Tasks.Snapshot().Count(t => t.AgentId == agentId && t.Role == role
            && t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched or AgentTaskStatus.Working));

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<bool> ClosesSeatAsync(Guid agentId, CancellationToken ct) =>
        throw new NotSupportedException();

    public void AddRun(AgentTask task, AgentTaskEvent created) => _pending = task;
    public void DetachRun(AgentTask task, AgentTaskEvent created) => _pending = null;

    public Task<bool> HasIncidentSinceAsync(Guid agentId, AgentIncidentKind kind, DateTime since, CancellationToken ct) =>
        throw new NotSupportedException();

    public void AddIncident(AgentIncident incident) => throw new NotSupportedException();
}
