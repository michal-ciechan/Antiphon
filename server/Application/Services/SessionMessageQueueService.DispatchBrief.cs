using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    internal sealed record DispatchBriefEnsureResult(DispatchBriefKind Kind, Guid? MessageId, bool Inserted)
    {
        /// <summary>
        /// CARD-1150 F10/F11: the post-commit delivery completed (<see cref="CompletedInput"/>), so
        /// the recipient may now be Working and a caller's later bookkeeping failure must not tear
        /// that session down. False for every refusal, failed delivery or no delivery, which keeps
        /// the pre-S2 failure path.
        /// </summary>
        public bool InputDelivered { get; init; }
    }

    /// <summary>
    /// Runs after the queue gate and the database transaction begin, and before the
    /// task row lock. Tests commit an attempt change that the lock must observe.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforeDispatchBriefRowLock { get; set; }

    internal async Task<DispatchBriefEnsureResult> EnsureDispatchBriefAsync(
        DispatchBriefEnsureRequest request, CancellationToken ct)
    {
        var gate = GetLock(request.SessionId);
        await gate.WaitAsync(ct);
        DispatchBriefEnsureResult result;
        var flush = FlushResult.Nothing;
        try
        {
            result = await EnsureDispatchBriefUnderLockAsync(request, ct);
            if (request.Recovery && result.Kind == DispatchBriefKind.Reuse)
                flush = await FlushIfIdleLockedAsync(request.SessionId, ct);
        }
        finally
        {
            gate.Release();
        }

        if (flush == FlushResult.Nothing) return result;
        await PublishQueueChangedAsync(await GetQueueAsync(request.SessionId, ct), ct);
        return result with { InputDelivered = CompletedInput(flush) };
    }

    private static readonly TimeSpan DispatchBriefHandoffDeadline = TimeSpan.FromSeconds(60);

    private async Task<DispatchBriefEnsureResult> EnsureDispatchBriefUnderLockAsync(
        DispatchBriefEnsureRequest request, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        AgentTask? task = null;
        var committed = false;
        var reading = request.Recovery;
        AgentSession? probe = null;
        RemoteSpillCourier.StagedSpill? staged = null;
        DispatchBriefEnsureResult result;
        await using (var tx = await store.BeginAsync(ct))
        try
        {
            if (BeforeDispatchBriefRowLock is { } beforeLock)
                await beforeLock(ct);

            await store.LockAgentTaskAsync(request.TaskId, ct);
            task = await store.FindTaskTrackedAsync(request.TaskId, ct);
            if (task is null)
            {
                reading = false;
                await tx.CommitAsync(ct);
                committed = true;
                return new DispatchBriefEnsureResult(DispatchBriefKind.Uncertain, null, false);
            }

            var session = await store.FindSessionUntrackedAsync(request.SessionId, ct);
            var marker = DelegationReportFormatter.TaskMarker(task.Id);
            var correlation = "task-input:" + task.Id.ToString("D") + ":";
            var related = await store.ListBriefRelatedAsync(request.SessionId, task.Id, correlation, marker, ct);
            var relatedIds = related.Select(m => m.Id).ToArray();
            if (relatedIds.Length > 0)
            {
                var custody = await store.ListBriefCustodyAsync(request.SessionId, relatedIds, ct);
                foreach (var row in custody)
                {
                    if (related.All(existing => existing.Id != row.Id))
                        related.Add(row);
                }
            }

            var prompts = (await store.ListBriefPromptsAsync(request.SessionId, marker, ct))
                .Select(t => new DispatchBriefPromptEvidence(t.AgentSessionId, t.Kind, t.Text, t.Timestamp, t.Sequence))
                .ToList();
            reading = false;

            var decision = DispatchBriefEvidence.Classify(
                request,
                new DispatchBriefTaskSnapshot(
                    task.Status,
                    task.Attempt,
                    task.AgentSessionId,
                    task.DispatchedAt,
                    session?.StartedAt,
                    task.Goal,
                    session?.AgentKind),
                related.Select(ToBriefEvidence).ToArray(),
                prompts,
                ReadAbsoluteSpill);

            // A stale recovery must never flush a newly attempted row. Keep the evidence
            // and the one permitted delivery under the same queue gate.
            if (request.Recovery && (session?.Status != SessionStatus.Running
                || task.Status != AgentTaskStatus.Dispatched
                || decision.Kind == DispatchBriefKind.Reuse && !related.All(DispatchBriefEvidence.Pristine)))
                return new DispatchBriefEnsureResult(DispatchBriefKind.Uncertain, null, false);

            if (decision.Kind == DispatchBriefKind.Absent)
            {
                if (session is null)
                    result = new DispatchBriefEnsureResult(DispatchBriefKind.Uncertain, null, false);
                else
                {
                    var (inserted, spill) = await InsertAbsentBriefAsync(store, task, session, request, ct);
                    staged = spill;
                    probe = session;
                    result = new DispatchBriefEnsureResult(DispatchBriefKind.Absent, inserted.Id, true);
                }
            }
            else
            {
                if (decision.Hold && task.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
                    StageBriefHold(store, task, decision.Reason ?? DispatchBriefEvidence.EvidenceUncertainReason);
                if (store.HasChanges)
                    await store.SaveAsync(ct);
                var messageId = decision.Kind is DispatchBriefKind.Reuse or DispatchBriefKind.Received
                    or DispatchBriefKind.AttemptOwned
                    ? related.FirstOrDefault(m => DispatchBriefEvidence.IsCurrentBrief(ToBriefEvidence(m), request))?.Id
                    : null;
                result = new DispatchBriefEnsureResult(decision.Kind, messageId, false);
            }

            await tx.CommitAsync(ct);
            committed = true;
        }
        catch (Exception ex)
        {
            if (reading)
                scope.ServiceProvider.GetService<DispatchBriefRecoveryAdmission>()?.ReadFailed(request.SessionId, ex);
            if (!committed)
            {
                try
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackEx) when (rollbackEx is not OperationCanceledException)
                {
                    _logger.LogDebug(rollbackEx, "Dispatch brief ensure rollback did not complete");
                }

                await store.DiscardUncommittedBriefAsync(task);
                if (staged is not null)
                    _remoteSpills?.Ack(request.SessionId, staged);
            }

            throw;
        }

        // The row and its retained payload are committed. Delivery-state probing comes after,
        // as in EnqueueAsync, so a failed probe cannot roll back the only brief (CARD-1150 F1).
        if (staged is not null)
            _remoteSpills?.Ack(request.SessionId, staged);
        if (probe is not null && probe.DefinitionName != GitHubReviewWorker.Definition
            && await _runtime.IsLiveOrUnknownAsync(probe, ct)
            && !await ReadWorkingAsync(store, probe.Id, ct))
        {
            using var deadline = new CancellationTokenSource(DispatchBriefHandoffDeadline, _timeProvider);
            using var send = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var delivery = await DeliverNextLockedAsync(store, request.SessionId, send.Token);
            result = result with { InputDelivered = CompletedInput(delivery) };
        }
        return result;
    }

    private async Task<(SessionQueuedMessage Row, RemoteSpillCourier.StagedSpill? Staged)> InsertAbsentBriefAsync(
        ISessionMessageQueueStore store,
        AgentTask task,
        AgentSession session,
        DispatchBriefEnsureRequest request,
        CancellationToken ct)
    {
        var pickup = session.DefinitionName == GitHubReviewWorker.Definition;
        var reported = pickup ? null : await RunnerBoundDelivery.ReportedBackendAsync(_runners, session.RunnerId, ct);
        var ceilings = AgentTaskDispatcher.CeilingsForBrief(
            _ptyProfile?.Ceilings, session.RunnerCwd, _delegationSettings, reported);
        var fitted = pickup ? GitHubReviewWorker.Brief(task) : AgentTaskDispatcher.FitBriefForTyping(
            task,
            _delegationSettings,
            ceilings,
            _logger,
            session.AgentKind,
            request.Refocus,
            runnerCwd: session.RunnerCwd,
            stageRemoteSpill: string.IsNullOrWhiteSpace(session.RunnerCwd)
                ? null
                : spill => StageRemoteSpill(session.Id, session.RunnerCwd, spill));
        if (SpecialistInputPolicy.Read(task.SpecialistInputPolicyJson) is not null)
        {
            fitted = await SpillQueueBodyAsync(
                session.Id, fitted, "", null, store, ct,
                specialistInputPolicyJson: task.SpecialistInputPolicyJson);
        }

        var trimmed = (fitted ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new ValidationException(nameof(fitted), "Message must not be empty.");

        var now = UtcNow();
        if (now.Kind != DateTimeKind.Utc)
            now = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        var dispatched = request.DispatchedAt.Kind == DateTimeKind.Utc
            ? request.DispatchedAt
            : DateTime.SpecifyKind(request.DispatchedAt, DateTimeKind.Utc);
        var created = now >= dispatched ? now : dispatched;
        var nextSequence = await store.NextQueueSequenceAsync(session.Id, ct);
        var row = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = session.Id,
            Body = trimmed,
            Status = QueuedMessageStatus.Pending,
            Sequence = nextSequence,
            CreatedAt = created,
            Origin = QueuedMessageOrigin.Delegation,
            ExecutionDeadlineAt = task.ExecutionDeadlineAt,
            ExecutionTaskId = task.Id,
            SpecialistInputPolicyJson = task.SpecialistInputPolicyJson,
        };
        var staged = BindStagedSpill(session.Id, row);
        store.Add(row);
        await store.SaveAsync(ct);
        return (row, staged);
    }

    private void StageBriefHold(ISessionMessageQueueStore store, AgentTask task, string reason)
    {
        if (task.Status == AgentTaskStatus.Blocked
            && string.Equals(task.FailureReason, reason, StringComparison.Ordinal))
            return;
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = reason;
        task.ConcurrencyToken = Guid.NewGuid();
        store.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Blocked,
            Detail = reason,
            At = UtcNow(),
        });
    }

    private static string? ReadAbsoluteSpill(string path)
    {
        if (!Path.IsPathRooted(path))
            return null;
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static DispatchBriefRowEvidence ToBriefEvidence(SessionQueuedMessage row) =>
        new(
            row.Id,
            row.AgentSessionId,
            row.Origin,
            row.Status,
            row.CreatedAt,
            row.ExecutionTaskId,
            row.SourceTaskId,
            row.SourceLandNotificationId,
            row.ConversationKey,
            row.ContentDigest,
            row.Body,
            row.RemoteSpillBody,
            row.RemoteSpillRelativePath,
            row.RulesCoveredByMessageId,
            row.DeliveryAttempts,
            row.DeliveryVerdict,
            row.LastDeliveryStartedAt,
            row.SentAt,
            row.CanceledAt,
            row.LastDeliveryGeneration,
            row.LastDeliveryBaselineSequence);
}
