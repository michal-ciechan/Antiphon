using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IPipelineHandoffActionStore
{
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    Task<AgentTask> ReadTaskAsync(Guid predecessorId, CancellationToken ct);
    Task<AgentTaskEvent?> FindSettlementAsync(Guid predecessorId, Guid eventId, DateTime? completedAt, CancellationToken ct);
    Task<string?> SuccessorFenceReasonAsync(AgentTask current, CancellationToken ct);
    Task<PipelineHandoffAction?> FindTrackedActionAsync(Guid predecessorId, PipelineHandoffActionRequest request, CancellationToken ct);
    Task ReloadAsync(PipelineHandoffAction action, CancellationToken ct);
    Task<PipelineHandoffObservation?> FindLatestObservationAsync(Guid actionId, CancellationToken ct);
    Task<bool> TaskExistsAsync(Guid predecessorId, CancellationToken ct);
    Task<List<PipelineHandoffAction>> ListActionsAsync(Guid predecessorId, CancellationToken ct);
    Task<PipelineHandoffAction?> FindActionAsync(Guid predecessorId, Guid actionId, CancellationToken ct);
    Task<PipelineHandoffAction> ReadTrackedActionAsync(Guid actionId, CancellationToken ct);
    Task<long?> MaxSequenceAsync(Guid actionId, CancellationToken ct);
    Task<PipelineHandoffAction> ReadActionAsync(Guid actionId, CancellationToken ct);
    Task<List<PipelineHandoffObservation>> ListObservationsAsync(Guid actionId, CancellationToken ct);
    Task<Card?> FindCardAsync(Guid id, CancellationToken ct);
    Task<CardWorkflowRun?> FindWorkflowAsync(Guid runId, CancellationToken ct);
    Task<AgentTaskLandNotification?> FindNotificationAsync(Guid id, CancellationToken ct);
    Task<SessionQueuedMessage?> FindQueueAsync(Guid id, CancellationToken ct);
    Task<DateTime> ReadGenerationAsync(Guid sessionId, CancellationToken ct);
    Task<TranscriptEntry?> FindReceiptPromptAsync(Guid sessionId, AgentTaskLandNotification note, SessionQueuedMessage queue, long receiptSequence, CancellationToken ct);
    void TrackNewAction(PipelineHandoffAction action);
    void AddObservation(PipelineHandoffObservation observation);
}
