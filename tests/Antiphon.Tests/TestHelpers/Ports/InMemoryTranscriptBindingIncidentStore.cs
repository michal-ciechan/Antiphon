using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="ITranscriptBindingIncidentStore"/>. Session ownership and channel bindings
/// are set directly (<see cref="Owners"/>, <see cref="ChannelBoundAgents"/>); <see cref="Incidents"/> holds the
/// committed incident rows, which <see cref="InMemoryAgentIncidentRecorder"/> writes only when its unit of work saves.
/// The owner query's dangling-agent filter and the real database error naming stay on Postgres
/// (TranscriptBindingIncidentTests, Phase9TranscriptBindingIncidentStoreTests).
/// </summary>
internal sealed class InMemoryTranscriptBindingIncidentStore : ITranscriptBindingIncidentStore
{
    public ConcurrentDictionary<Guid, Guid> Owners { get; } = new();
    public ConcurrentDictionary<Guid, bool> ChannelBoundAgents { get; } = new();
    public InMemoryRows<AgentIncident> Incidents { get; } = new(incident => incident.Id);

    public Task<Guid?> ResolveOwningAgentIdAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Owners.TryGetValue(sessionId, out var owner) ? owner : (Guid?)null);

    public Task<bool> HasChannelBindingAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(ChannelBoundAgents.ContainsKey(agentId));

    public Task<bool> HasStuckIncidentSinceAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        Task.FromResult(Incidents.Any(i => i.SessionId == sessionId
            && i.Kind == AgentIncidentKind.TranscriptBindStuck
            && i.CreatedAt >= since));

    public string DescribeWriteFailure(Exception exception) => exception.GetBaseException().Message;
}

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IAgentIncidentRecorder"/> for one unit of work, standing in for the
/// supervisor's write: it stages an <see cref="AgentIncident"/> (as the supervisor adds one to the scoped context) and
/// commits it to <see cref="InMemoryTranscriptBindingIncidentStore.Incidents"/> only when the unit of work saves.
/// Every call, with its alert flag, is also kept in <see cref="Calls"/>, in order.
/// </summary>
internal sealed class InMemoryAgentIncidentRecorder : IAgentIncidentRecorder
{
    private readonly InMemoryTranscriptBindingIncidentStore _store;
    private readonly List<AgentIncident> _staged = [];

    public InMemoryAgentIncidentRecorder(
        InMemoryTranscriptBindingIncidentStore store,
        InMemoryUnitOfWork unitOfWork,
        ConcurrentQueue<RecordedIncident> calls)
    {
        _store = store;
        Calls = calls;
        unitOfWork.Participate(Flush, () => _staged.Clear());
    }

    public ConcurrentQueue<RecordedIncident> Calls { get; }

    public Task RecordIncidentAsync(
        Guid? agentId, Guid? sessionId, AgentIncidentKind kind, AlertSeverity severity, string message,
        int? exitCode = null, string? failureReason = null, bool raiseAlert = true, CancellationToken ct = default)
    {
        _staged.Add(new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = agentId,
            SessionId = sessionId,
            Kind = kind,
            Severity = severity,
            Message = message,
            ExitCode = exitCode,
            FailureReason = failureReason,
            CreatedAt = DateTime.UtcNow,
        });
        Calls.Enqueue(new RecordedIncident(agentId, sessionId, kind, severity, message, failureReason, raiseAlert));
        return Task.CompletedTask;
    }

    private void Flush()
    {
        foreach (var incident in _staged)
            _store.Incidents.Insert(incident);
        _staged.Clear();
    }
}

internal sealed record RecordedIncident(
    Guid? AgentId,
    Guid? SessionId,
    AgentIncidentKind Kind,
    AlertSeverity Severity,
    string Message,
    string? FailureReason,
    bool RaiseAlert);
