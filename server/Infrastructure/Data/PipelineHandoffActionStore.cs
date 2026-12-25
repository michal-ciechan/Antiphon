using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PipelineHandoffActionStore(AppDbContext db) : IPipelineHandoffActionStore
{
    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentTask> ReadTaskAsync(Guid predecessorId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == predecessorId, ct);

    public Task<AgentTaskEvent?> FindSettlementAsync(Guid predecessorId, Guid eventId, DateTime? completedAt, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().SingleOrDefaultAsync(e =>
            e.Id == eventId && e.AgentTaskId == predecessorId
            && e.Type == AgentTaskEventType.Completed && e.At == completedAt, ct);

    public Task<string?> SuccessorFenceReasonAsync(AgentTask current, CancellationToken ct) =>
        TaskSuccessorFence.ReasonAsync(db, current, ct);

    public Task<PipelineHandoffAction?> FindTrackedActionAsync(Guid predecessorId, PipelineHandoffActionRequest request, CancellationToken ct) =>
        db.PipelineHandoffActions.SingleOrDefaultAsync(a =>
            a.PredecessorTaskId == predecessorId && a.Attempt == request.Attempt
            && a.SettlementEventId == request.SettlementEventId && a.NextStage == request.NextStage
            && a.WorkflowRunId == request.WorkflowRunId
            && a.PipelineDefinitionRevisionId == request.PipelineDefinitionRevisionId
            && a.CurrentStageId == request.CurrentStageId && a.WorkflowUpdatedAt == request.WorkflowUpdatedAt, ct);

    public Task ReloadAsync(PipelineHandoffAction action, CancellationToken ct) =>
        db.Entry(action).ReloadAsync(ct);

    public Task<PipelineHandoffObservation?> FindLatestObservationAsync(Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffObservations.AsNoTracking()
            .Where(o => o.ActionId == actionId).OrderByDescending(o => o.Sequence).FirstOrDefaultAsync(ct);

    public Task<bool> TaskExistsAsync(Guid predecessorId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.Id == predecessorId, ct);

    public Task<List<PipelineHandoffAction>> ListActionsAsync(Guid predecessorId, CancellationToken ct) =>
        db.PipelineHandoffActions.AsNoTracking().Where(a => a.PredecessorTaskId == predecessorId)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);

    public Task<PipelineHandoffAction?> FindActionAsync(Guid predecessorId, Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffActions.AsNoTracking().SingleOrDefaultAsync(a =>
            a.Id == actionId && a.PredecessorTaskId == predecessorId, ct);

    public Task<PipelineHandoffAction> ReadTrackedActionAsync(Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffActions.SingleAsync(a => a.Id == actionId, ct);

    public Task<long?> MaxSequenceAsync(Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffObservations.Where(o => o.ActionId == actionId)
            .Select(o => (long?)o.Sequence).MaxAsync(ct);

    public Task<PipelineHandoffAction> ReadActionAsync(Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffActions.AsNoTracking().SingleAsync(a => a.Id == actionId, ct);

    public Task<List<PipelineHandoffObservation>> ListObservationsAsync(Guid actionId, CancellationToken ct) =>
        db.PipelineHandoffObservations.AsNoTracking().Where(o => o.ActionId == actionId)
            .OrderBy(o => o.Sequence).ToListAsync(ct);

    public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);

    public Task<CardWorkflowRun?> FindWorkflowAsync(Guid runId, CancellationToken ct) =>
        db.CardWorkflowRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);

    public Task<AgentTaskLandNotification?> FindNotificationAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking().SingleOrDefaultAsync(n => n.Id == id, ct);

    public Task<SessionQueuedMessage?> FindQueueAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().SingleOrDefaultAsync(q => q.Id == id, ct);

    public Task<DateTime> ReadGenerationAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => s.StartedAt).SingleOrDefaultAsync(ct);

    public async Task<TranscriptEntry?> FindReceiptPromptAsync(Guid sessionId, AgentTaskLandNotification note, SessionQueuedMessage queue, long receiptSequence, CancellationToken ct)
    {
        var prompts = LandNoteReceipt.Prompts(db.TranscriptEntries.AsNoTracking(), sessionId,
            note.IsLegacy, note.Kind, queue.LastDeliveryBaselineSequence, queue.LastDeliveryStartedAt, 0);
        return prompts is null ? null : await prompts.SingleOrDefaultAsync(p => p.Sequence == receiptSequence, ct);
    }

    public void TrackNewAction(PipelineHandoffAction action)
    {
        if (db.Entry(action).State == EntityState.Detached) db.PipelineHandoffActions.Add(action);
    }

    public void AddObservation(PipelineHandoffObservation observation) => db.PipelineHandoffObservations.Add(observation);
}
