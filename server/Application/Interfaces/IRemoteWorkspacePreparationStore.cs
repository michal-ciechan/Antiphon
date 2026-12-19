using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Persistence used by one scoped remote workspace preparation.</summary>
public interface IRemoteWorkspacePreparationStore
{
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);
    Task<MirrorBindingExpectation?> BeginMirrorPreparationAsync(AgentTask task, string sha, string repository, CancellationToken ct);
    Task<WorkspaceSlotDecision> ResolveSlotDecisionAsync(AgentTask task, MirrorBindingExpectation? expectation, DateTime at, CancellationToken ct);
    Task<bool> CaptureMirrorBindingAsync(CompletedCardWorkspaceBinding binding, CancellationToken ct, string? slotId, int? slotGeneration);
    Task<bool> RecordPathAsync(Guid taskId, int attempt, string? runnerId, string? path, CancellationToken ct,
        string? slotId, int? slotGeneration, Guid? preparationId);
    Task PublishReadyAsync(Guid taskId, int attempt, string? runnerId, IEventBus events, ILogger logger, CancellationToken ct);
    void RecordSlotDecisionCleared(Guid taskId, MirrorBindingExpectation expectation, WorkspaceSlotDecision decision, string refusal, DateTime now);
    void AddEvent(AgentTaskEvent entry);
    Task IncrementFailureAsync(Guid taskId, DateTime notBefore, CancellationToken ct);
}
