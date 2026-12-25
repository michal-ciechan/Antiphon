using Antiphon.Server.Application.Core;
using System.Globalization;
using System.Security.Cryptography;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Explicit caller accounting only. No scanner, timer, delivery receipt or read creates a
/// consumption record. Child admission is a separate operation owned by the admission boundary.
/// </summary>
public sealed class PipelineHandoffActionService(
    IPipelineHandoffActionStore store, IUnitOfWork unitOfWork, IRowLocks locks,
    TimeProvider clock, IServiceScopeFactory? scopes = null)
{
    public async Task<PipelineHandoffActionDto> RecordAsync(Guid predecessorId,
        PipelineHandoffActionRequest request, string actor, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        // PostgreSQL stores microseconds; replay must compare the canonical persisted value.
        if (request.NextObservationAt is { } nextObservation)
            request = request with { NextObservationAt = new DateTime(nextObservation.Ticks - nextObservation.Ticks % 10, nextObservation.Kind) };
        Validate(request, actor, now);
        var predecessor = await store.FindTaskAsync(predecessorId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), predecessorId);
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        // The shared admission/close order starts at the card. Locking the predecessor also
        // serializes the first insert before an action row exists.
        if (predecessor.CardId is Guid cardId)
            await locks.LockAsync<Card>(cardId, ct);
        await locks.LockAsync<AgentTask>(predecessorId, ct);
        var current = await store.ReadTaskAsync(predecessorId, ct);
        if (current.CardId != predecessor.CardId || current.ProjectId != predecessor.ProjectId
            || current.Attempt != request.Attempt || current.Status != AgentTaskStatus.Succeeded
            || current.NextStage is not { } next || !PipelineHandoff.TryToStageRole(next, out var role)
            || role != request.NextStage)
            throw Refuse("predecessor_changed");
        var settlement = await store.FindSettlementAsync(predecessorId, request.SettlementEventId, current.CompletedAt, ct)
            ?? throw Refuse("settlement_changed");
        if (await store.SuccessorFenceReasonAsync(current, ct) is not null)
            throw Refuse("successor_held");
        await RequireWorkflowAsync(current, request, ct);

        var action = await store.FindTrackedActionAsync(predecessorId, request, ct);
        if (action is not null)
        {
            await locks.LockAsync<PipelineHandoffAction>(action.Id, ct);
            await store.ReloadAsync(action, ct);
        }
        var last = action is null ? null : await store.FindLatestObservationAsync(action.Id, ct);
        if (last is not null && request.ExpectedObservationSequence == last.Sequence - 1
            && last.ReasonCode == request.ReasonCode && last.Detail == request.Detail
            && last.NextObservationAt == request.NextObservationAt && last.Actor == actor
            && SameReceipt(action!, request.Receipt))
        {
            await transaction.CommitAsync(ct);
            return await ReadAsync(action!, ct);
        }
        if (request.ExpectedObservationSequence != (last?.Sequence ?? 0))
            throw Refuse("observation_changed");
        if (request.NextObservationAt is { } due && due <= now)
            throw new ValidationException("nextObservationAt", "A new observation must be scheduled in the future.");
        if (action?.ChildTaskId is not null) throw Refuse("already_requested");
        action ??= new PipelineHandoffAction
        {
            Id = Guid.NewGuid(), PredecessorTaskId = predecessorId, Attempt = request.Attempt,
            SettlementEventId = request.SettlementEventId, NextStage = request.NextStage,
            CardId = current.CardId, ProjectId = current.ProjectId,
            WorkflowRunId = request.WorkflowRunId, PipelineDefinitionRevisionId = request.PipelineDefinitionRevisionId,
            CurrentStageId = request.CurrentStageId, WorkflowUpdatedAt = request.WorkflowUpdatedAt,
            SettledAt = settlement.At, CreatedAt = now, Actor = actor, RecipientSessionId = current.ParentSessionId,
        };
        store.TrackNewAction(action);
        if (request.Receipt is { } receipt)
        {
            if (action.NotificationId is not null && !SameReceipt(action, receipt)) throw Refuse("receipt_changed");
            await BindReceiptAsync(action, current, receipt, ct);
        }
        else if (action.NotificationId is not null) throw Refuse("receipt_changed");
        action.ConsumedAt ??= now;
        // A hold followed by eligible starts a new five-minute window. Another eligible
        // observation in the same window does not move it.
        if (request.ReasonCode == "eligible" && action.ReasonCode != "eligible")
            action.EligibleAt = now;
        action.ReasonCode = request.ReasonCode;
        action.NextObservationAt = request.NextObservationAt;
        store.AddObservation(new PipelineHandoffObservation
        {
            Id = Guid.NewGuid(), ActionId = action.Id, Sequence = (last?.Sequence ?? 0) + 1,
            ReasonCode = request.ReasonCode, Detail = request.Detail, Actor = actor,
            ObservedAt = now, NextObservationAt = request.NextObservationAt,
        });
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return await ReadAsync(action, ct);
    }

    public async Task<IReadOnlyList<PipelineHandoffActionDto>> GetAsync(Guid predecessorId, CancellationToken ct)
    {
        if (!await store.TaskExistsAsync(predecessorId, ct))
            throw new NotFoundException(nameof(AgentTask), predecessorId);
        var actions = await store.ListActionsAsync(predecessorId, ct);
        var results = new List<PipelineHandoffActionDto>();
        foreach (var action in actions) results.Add(await ReadAsync(action, ct, tolerateChildMismatch: true));
        return results;
    }

    public async Task<AgentTaskCreatedDto> RequestChildAsync(Guid predecessorId, Guid actionId,
        PipelineHandoffChildRequest request, AgentTaskService.Caller caller, string actor, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        var action = await store.FindActionAsync(predecessorId, actionId, ct)
            ?? throw new NotFoundException("PipelineHandoffAction", actionId);
        if (!caller.IsOperator && (action.RecipientSessionId is null || action.RecipientSessionId != caller.SessionId))
            throw new ForbiddenException("Only the completion recipient may request its child.", "handoff_recipient_denied");
        try
        {
            // This is the explicit caller pilot. A tracker/scheduled trigger needs its own
            // activated policy and is not granted authority by this endpoint.
            if (request.Trigger != "caller") throw Refuse("trigger_held");
            if (!request.AcceptSpend) throw Refuse("spend_held");
            if (request.Task is null) throw new ValidationException("task", "A child request is required.");
            if (action.ChildTaskId is Guid childId)
            {
                if (action.RequestDigest != AgentTaskService.HandoffRequestDigest(request.Task)) throw Refuse("request_changed");
                var child = await store.FindTaskAsync(childId, ct);
                if (child is null || child.CardId != action.CardId || child.ProjectId != action.ProjectId
                    || child.Role != action.NextStage) throw Refuse("child_mismatch");
                // Recovery of a committed request must not spend again or re-run launch gates.
                return new(child.Id, DelegationReportFormatter.Short(child.Id), child.Status, child.ModelLevel,
                    null, child.AgentKind, CardId: child.CardId, RequiredPlatform: child.RequiredPlatform,
                    RunnerId: RunnerRequestIntent.DisplayRunnerId(child.RunnerId));
            }
            await using var scope = (scopes ?? throw new InvalidOperationException("Child admission requires an owned scope."))
                .CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                .CreateAsync(request.Task, caller, actionId, ct, acceptSpend: request.AcceptSpend, admissionWait: admissionWait);
        }
        catch (HttpException error) when (error.StatusCode is 409 or 422)
        {
            // Create owns its transaction; persist a refusal only after that scope has rolled
            // back. A committed child (including a lost response) is never relabeled as held.
            await RecordRefusalAsync(action, error, actor, ct);
            throw;
        }
    }

    private async Task RecordRefusalAsync(PipelineHandoffAction observed, HttpException error, string actor, CancellationToken ct)
    {
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        if (observed.CardId is Guid cardId)
            await locks.LockAsync<Card>(cardId, ct);
        await locks.LockAsync<PipelineHandoffAction>(observed.Id, ct);
        var action = await store.ReadTrackedActionAsync(observed.Id, ct);
        await store.ReloadAsync(action, ct);
        if (action.ChildTaskId is not null) { await tx.CommitAsync(ct); return; }
        var code = error.Code ?? "validation_failed";
        var reason = code switch
        {
            "handoff_dependency_held" => "dependency",
            "handoff_overlap_held" => "overlap",
            "handoff_capacity_held" or "concurrency_limit" => "capacity",
            "subscription_quota_low" => "quota",
            "handoff_spend_held" or "handoff_trigger_held" or "handoff_decision_held" or "handoff_override_held" => "decision",
            _ when error is ValidationException validation && validation.Errors.Keys.Any(k =>
                k.Equals("RunnerId", StringComparison.OrdinalIgnoreCase) || k.Equals("RequiredPlatform", StringComparison.OrdinalIgnoreCase)) => "placement",
            _ => "evidence",
        };
        var sequence = await store.MaxSequenceAsync(action.Id, ct) ?? 0;
        var now = clock.GetUtcNow().UtcDateTime;
        action.ReasonCode = reason;
        action.NextObservationAt = now.AddMinutes(5);
        store.AddObservation(new PipelineHandoffObservation
        {
            Id = Guid.NewGuid(), ActionId = action.Id, Sequence = sequence + 1, Actor = actor,
            ReasonCode = reason, Detail = "Child request refused: " + code,
            ObservedAt = now, NextObservationAt = action.NextObservationAt,
        });
        await unitOfWork.SaveAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<PipelineHandoffActionDto> ReadAsync(PipelineHandoffAction action, CancellationToken ct,
        bool tolerateChildMismatch = false)
    {
        // Always fetch a detached snapshot: projection must not write cached task clocks back.
        var snapshot = await store.ReadActionAsync(action.Id, ct);
        var child = snapshot.ChildTaskId is { } childId
            ? await store.FindTaskAsync(childId, ct) : null;
        var mismatch = snapshot.ChildTaskId is not null && (child is null || child.CardId != snapshot.CardId
            || child.ProjectId != snapshot.ProjectId || child.Role != snapshot.NextStage);
        if (mismatch)
        {
            // A list read still returns the other actions. One foreign child is not a 409 for the GET.
            if (!tolerateChildMismatch) throw Refuse("child_mismatch");
            child = null;
        }
        snapshot.ChildCreatedAt = child?.CreatedAt;
        snapshot.ChildDispatchedAt = child?.DispatchedAt;
        var history = await store.ListObservationsAsync(action.Id, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        bool? timely = snapshot.EligibleAt is { } eligible && child is not null
            ? child.CreatedAt >= eligible && child.CreatedAt - eligible <= TimeSpan.FromMinutes(5) : null;
        var unexplained = RequiresInvestigation(snapshot, history, child, now);
        return new(snapshot, history, timely, unexplained);
    }

    /// <summary>
    /// An eligibility gap over 15 minutes stays investigated after a later consumed record.
    /// A hold whose next observation is already past is investigated too.
    /// </summary>
    private static bool RequiresInvestigation(PipelineHandoffAction snapshot,
        IReadOnlyList<PipelineHandoffObservation> history, AgentTask? child, DateTime now)
    {
        if (child is null && snapshot.NextObservationAt is { } due && now > due)
            return true;
        DateTime? open = null;
        foreach (var observation in history)
        {
            if (observation.ReasonCode == "eligible")
            {
                open ??= observation.ObservedAt;
                continue;
            }
            if (open is { } start && UnexplainedGap(start, observation.ObservedAt, child?.CreatedAt))
                return true;
            open = null;
        }
        return open is { } still && UnexplainedGap(still,
            child?.CreatedAt is { } created && created >= still ? created : now, child?.CreatedAt);
    }

    private static bool UnexplainedGap(DateTime start, DateTime end, DateTime? childCreated)
    {
        if (childCreated is { } created && created >= start && created - start <= TimeSpan.FromMinutes(15))
            return false;
        return end - start > TimeSpan.FromMinutes(15);
    }

    private async Task RequireWorkflowAsync(AgentTask predecessor, PipelineHandoffActionRequest request, CancellationToken ct)
    {
        var card = predecessor.CardId is { } id
            ? await store.FindCardAsync(id, ct) : null;
        if (card?.ActiveWorkflowRunId != request.WorkflowRunId) throw Refuse("workflow_changed");
        if (request.WorkflowRunId is { } runId)
        {
            var run = await store.FindWorkflowAsync(runId, ct);
            if (run is null || run.CardId != predecessor.CardId
                || run.PipelineDefinitionRevisionId != request.PipelineDefinitionRevisionId
                || run.CurrentStageId != request.CurrentStageId || run.UpdatedAt != request.WorkflowUpdatedAt)
                throw Refuse("workflow_changed");
        }
        else if (request.PipelineDefinitionRevisionId is not null || request.CurrentStageId is not null
            || request.WorkflowUpdatedAt is not null) throw Refuse("workflow_changed");
    }

    private async Task BindReceiptAsync(PipelineHandoffAction action, AgentTask predecessor,
        PipelineHandoffReceiptReference receipt, CancellationToken ct)
    {
        var note = await store.FindNotificationAsync(receipt.NotificationId, ct);
        var queue = await store.FindQueueAsync(receipt.QueueId, ct);
        var generation = await store.ReadGenerationAsync(receipt.RecipientSessionId, ct);
        var rendering = TaskCompletionNotification.TryReadDelivery(note?.CompletionDeliveryJson);
        if (note is null || queue is null || rendering is null || note.TaskId != predecessor.Id
            || note.SourceEventId != action.SettlementEventId || note.Kind != LandNotificationKind.TaskCompletion
            || note.State != LandNotificationState.Confirmed || note.ConfirmedAt is null
            || note.QueueMessageId != queue.Id || queue.SourceLandNotificationId != note.Id
            || queue.SourceTaskId != predecessor.Id || note.ParentSessionId != receipt.RecipientSessionId
            || predecessor.ParentSessionId != receipt.RecipientSessionId || queue.AgentSessionId != receipt.RecipientSessionId
            || queue.DeliveryAttempts == 0 || queue.LastDeliveryGeneration != receipt.RecipientGeneration
            || generation != receipt.RecipientGeneration || note.ConfirmingPromptSequence != receipt.ReceiptSequence
            || !rendering.MemberQueueIds.Contains(queue.Id)
            || !string.Equals(rendering.WireSha256, receipt.WireDigest, StringComparison.OrdinalIgnoreCase))
            throw Refuse("foreign_receipt");
        var prompt = await store.FindReceiptPromptAsync(receipt.RecipientSessionId, note, queue, receipt.ReceiptSequence, ct);
        if (prompt?.Text is null || !LandNoteReceiptMatch.IsReceipt(rendering.WireText, prompt.Text))
            throw Refuse("foreign_receipt");
        if (rendering.SpillPath is { } path)
        {
            try
            {
                await using var stream = File.OpenRead(path);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                if (!string.Equals(hash, rendering.SpillSha256, StringComparison.OrdinalIgnoreCase)) throw Refuse("foreign_receipt");
            }
            catch (IOException) { throw Refuse("foreign_receipt"); }
            catch (UnauthorizedAccessException) { throw Refuse("foreign_receipt"); }
        }
        action.NotificationId = note.Id; action.QueueId = queue.Id;
        action.RecipientSessionId = receipt.RecipientSessionId;
        action.RecipientGeneration = receipt.RecipientGeneration.ToString("O", CultureInfo.InvariantCulture);
        action.ReceiptSequence = receipt.ReceiptSequence; action.WireDigest = rendering.WireSha256;
        action.NotifiedAt = note.CreatedAt; action.ReceivedAt = note.ConfirmedAt;
    }

    private static bool SameReceipt(PipelineHandoffAction action, PipelineHandoffReceiptReference? receipt) =>
        receipt is null ? action.NotificationId is null : action.NotificationId == receipt.NotificationId
        && action.QueueId == receipt.QueueId && action.RecipientSessionId == receipt.RecipientSessionId
        && action.RecipientGeneration == receipt.RecipientGeneration.ToString("O", CultureInfo.InvariantCulture)
        && action.ReceiptSequence == receipt.ReceiptSequence
        && string.Equals(action.WireDigest, receipt.WireDigest, StringComparison.OrdinalIgnoreCase);

    private static void Validate(PipelineHandoffActionRequest request, string actor, DateTime now)
    {
        var hold = request.ReasonCode is "dependency" or "decision" or "capacity" or "overlap"
            or "priority" or "evidence" or "quota" or "placement";
        if ((!hold && request.ReasonCode is not ("consumed" or "eligible"))
            || string.IsNullOrWhiteSpace(request.Detail) || request.Detail.Length > 2000
            || string.IsNullOrWhiteSpace(actor) || actor.Length > 200
            || request.Attempt < 0 || request.ExpectedObservationSequence < 0 || request.SettlementEventId == Guid.Empty
            || (hold && request.NextObservationAt is null)
            || (request.NextObservationAt is { Kind: not DateTimeKind.Utc })
            || (request.WorkflowUpdatedAt is { Kind: not DateTimeKind.Utc })
            || (request.Receipt is { RecipientGeneration.Kind: not DateTimeKind.Utc }))
            throw new ValidationException("request", "A current handoff, bounded reason and future UTC observation time for a hold are required.");
    }

    private static ConflictException Refuse(string code) => new("The handoff observation is stale or unproven.", "handoff_" + code);
}
