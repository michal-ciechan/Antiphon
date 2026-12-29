using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    // The in-process recipient has no composer, terminal or file system. It accepts one complete
    // inline task envelope on its own generation, through the same idle gate as terminal recipients.
    private async Task<FlushResult> DeliverPickupAsync(AgentSession session, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IGitHubReviewPickupStore>();
        var queue = services.GetRequiredService<ISessionMessageQueueStore>();
        var sessions = services.GetRequiredService<IAgentSessionStore>();
        var current = await sessions.RequireSessionAsync(session.Id, ct);
        if (current.Status != SessionStatus.Running || current.StartedAt != session.StartedAt
            || await store.SessionTaskAsync(session.Id, ct) is not { } task
            || await store.ForTaskAsync(task.Id, ct) is not { } key
            || await store.BriefAsync(task.Id, session.Id, ct) is not { } row)
            return FlushResult.Nothing;

        if (task.Status == AgentTaskStatus.Working && row.Status == QueuedMessageStatus.Sent
            && row.LastDeliveryGeneration == session.StartedAt)
        {
            if (row.DeliveryVerdict is null && row.LastDeliveryBaselineSequence is long baseline
                && (await TryFindConfirmingRecordAsync(session.Id, row.Body, baseline, ct, requireCompleteUserPrompt: true)).Complete)
            {
                row.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
                row.DeliveryVerdictAt = UtcNow();
                return await FinishAsync(task.Result != null) ? FlushResult.LateConfirmed : FlushResult.Nothing;
            }
            if (row.LastDeliveryStartedAt < UtcNow() - TimeSpan.FromMinutes(5))
                await FinishAsync(false);
            return FlushResult.Nothing;
        }
        if (task.Status != AgentTaskStatus.Dispatched || row.Status != QueuedMessageStatus.Pending
            || row.DeliveryAttempts != 0 || row.CreatedAt < task.DispatchedAt)
            return FlushResult.Nothing;

        var floor = await queue.MaxTranscriptSequenceAsync(session.Id, ct) ?? 0;
        row.SentAt = row.LastDeliveryStartedAt = UtcNow();
        row.LastDeliveryGeneration = session.StartedAt;
        row.LastDeliveryBaselineSequence = floor;
        row.Status = QueuedMessageStatus.Sent;
        row.DeliveryAttempts++;
        task.Status = AgentTaskStatus.Working;
        task.ConcurrencyToken = Guid.NewGuid();
        await queue.SaveAsync(ct);

        string? result = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120), _timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var worker = services.GetRequiredService<GitHubReviewWorker>();
            result = await worker.SubmitAsync(task, key, row.Body, OnSubmitted, linked.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Restricted review failed for task {TaskId} ({Type})", task.Id, ex.GetType().Name);
        }

        // A refused tool call or malformed reply fails the task even when the entire brief arrived.
        var confirmation = await TryFindConfirmingRecordAsync(session.Id, row.Body, floor, ct, requireCompleteUserPrompt: true);
        if (confirmation.Complete && result != null)
        {
            task.Result = result;
            await queue.SaveAsync(ct);
        }
        row.DeliveryVerdict = confirmation.Complete ? DeliveryVerdict.Delivered : DeliveryVerdict.NoTranscriptRecord;
        row.DeliveryVerdictAt = UtcNow();
        if (!await FinishAsync(task.Result != null)) return FlushResult.Nothing;
        return row.DeliveryVerdict == DeliveryVerdict.Delivered ? FlushResult.Delivered : FlushResult.Failed;

        async Task OnSubmitted(string accepted)
        {
            var timestamp = _timeProvider.GetUtcNow();
            await _runtime.ObserveTranscriptAsync(new SessionRunnerTranscriptEvent(session.Id, floor + 1,
                TranscriptKinds.UserPrompt, null, null, timestamp, "user", accepted, null, null, null, null, null), ct);
            await _runtime.ObserveTranscriptAsync(new SessionRunnerTranscriptEvent(session.Id, floor + 2,
                TranscriptKinds.TurnEnd, null, null, timestamp, null, null, null, null, null, null, null), ct);
        }

        async Task<bool> FinishAsync(bool succeeded)
        {
            var tasks = services.GetRequiredService<IAgentTaskStore>();
            await using var tx = await queue.BeginAsync(ct);
            await queue.RowLocks.LockForNoKeyUpdateAsync<AgentTask>(task.Id, ct);
            await queue.RowLocks.LockForNoKeyUpdateAsync<AgentSession>(session.Id, ct);
            // The worker and transcript check run outside this transaction. A settlement
            // or a replacement generation can win before we take both locks.
            if (await tasks.FindTaskUntrackedAsync(task.Id, ct) is not { Status: AgentTaskStatus.Working } owner
                || owner.AgentSessionId != session.Id || owner.Attempt != task.Attempt
                || owner.ConcurrencyToken != task.ConcurrencyToken
                || await tasks.FindSessionUntrackedAsync(session.Id, ct) is not { Status: SessionStatus.Running } live
                || live.StartedAt != session.StartedAt)
                return false;
            var now = UtcNow();
            task.CompletedAt = now;
            task.Status = succeeded ? AgentTaskStatus.Succeeded : AgentTaskStatus.Failed;
            task.ConcurrencyToken = Guid.NewGuid();
            current.Status = succeeded ? SessionStatus.Stopped : SessionStatus.Failed;
            current.EndedAt = now;
            if (await sessions.FindAgentByPersistentSessionTrackedAsync(session.Id.ToString(), ct) is { } seat)
                tasks.RemoveAgent(seat);
            task.AgentId = null;
            tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = session.Id, At = now,
                Type = succeeded ? AgentTaskEventType.Completed : AgentTaskEventType.Failed,
                Detail = succeeded ? "Verification completed" : "Restricted verification failed"
            });
            await queue.SaveAsync(ct);
            await tx.CommitAsync(ct);
            await services.GetRequiredService<IEventBus>().PublishToAllAsync("AgentTaskChanged",
                new { taskId = task.Id, rootId = task.RootTaskId }, ct);
            return true;
        }
    }
}
