using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Bounded durable work for the existing completion pump. Queue state is never receipt.</summary>
internal sealed class TaskSupervisionNoticeService(ITaskSupervisionNoticeStore store, IUnitOfWork unitOfWork,
    ILateFailedReportDiscovery lateReports, SessionMessageQueueService queue, TimeProvider clock)
{
    /// <summary>
    /// CARD-1709: how long one recovery pass waits for a recipient's queue lock before leaving that
    /// recipient's notices for the next pass.
    /// </summary>
    internal static readonly TimeSpan ScanQueueLockWait = TimeSpan.FromSeconds(1);

    /// <param name="busySessions">
    /// CARD-1709: set by the completion recovery pass only. Its enqueue waits at most <see cref="ScanQueueLockWait"/>
    /// for the recipient's queue lock; a recipient whose lock is still held joins this set, and its notices
    /// in the same pass are skipped unchanged, so they keep their order and retry on the next pass.
    /// </param>
    internal async Task RecoverAsync(Guid? taskId, CancellationToken ct, ISet<Guid>? busySessions = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var errors = new List<Exception>();
        var discovered = new List<TaskSupervisionNotice>();
        // Discard a failed item's unsaved changes before processing the next row.
        async Task IsolateAsync(Func<Task> work)
        {
            unitOfWork.Discard();
            try
            {
                await work();
                await unitOfWork.SaveAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                unitOfWork.Discard();
                errors.Add(ex);
            }
        }
        // Delivery and report discovery have independent clocks. Closed watches use no scan slot.
        var rows = await store.ListDueAsync(taskId, now, 24, ct);
        if (rows.Count < 32)
        {
            foreach (var task in await store.ListFailedWithoutNoticeAsync(taskId, 32 - rows.Count, ct))
                await IsolateAsync(async () =>
                {
                    var failed = await store.LatestFailedEventAsync(task.Id, ct);
                    await TaskSupervisionNoticeWriter.RecordFailureAsync(store, task, failed, now, historical: true, reported: false, ct);
                    await unitOfWork.SaveAsync(ct);
                    rows.AddRange(store.TrackedNotices().Where(n => n.CreatedAt == now));
                });
        }
        // A Told receipt does not close discovery; exit alone is not transcript EOF.
        foreach (var saved in rows.Where(n => n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate))
            await IsolateAsync(async () =>
            {
                var failure = await store.LoadTrackedAsync(saved.Id, ct);
                if (failure.ReportWatchClosedAt is not null || failure.ReportForwardedAt is not null
                    || failure.NextReportScanAt > now) return;
                if (failure.SessionStartedAt is null || failure.SessionStartedAt == default(DateTime)
                    || failure.SessionId is null)
                {
                    CloseReportWatch(failure, now, "legacy_identity_unknown", deliveryImpossible: true);
                    return;
                }
                var task = await store.FindTaskAsync(failure.TaskId, ct);
                if (task is null || task.Attempt != failure.Attempt || task.AgentSessionId != failure.SessionId
                    || task.DispatchedAt != failure.DispatchedAt || task.ParentSessionId != failure.ParentSessionId
                    || !await SourceCurrentAsync(store, task, failure, ct))
                {
                    CloseReportWatch(failure, now, "report_attribution_superseded", deliveryImpossible: true);
                    failure.State = TaskSupervisionNoticeState.Superseded;
                    return;
                }
                await lateReports.DiscoverAsync(task, failure, now, ct);
                discovered.AddRange(store.TrackedNotices().Where(n =>
                    n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent && n.CreatedAt == now));
                if (failure.ReportWatchClosedAt is null)
                {
                    var attempt = Math.Min(failure.ReportScanAttempts ?? 0, 30);
                    failure.ReportScanAttempts = attempt + 1;
                    failure.NextReportScanAt = now.AddMinutes(attempt switch
                        { 0 => 1, 1 => 2, 2 => 4, 3 => 8, 4 => 15, 5 => 30, _ => 60 });
                }
            });
        var deliveries = rows.Concat(discovered)
            .DistinctBy(n => n.Id).OrderBy(n => n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent ? 0 : 1).Take(32).ToList();
        foreach (var saved in deliveries.Where(n => n.State == TaskSupervisionNoticeState.Pending))
            await IsolateAsync(async () =>
            {
                var notice = await store.LoadTrackedAsync(saved.Id, ct);
                if (notice.State != TaskSupervisionNoticeState.Pending) return;
                var row = await store.FindNoticeMessageAsync(notice.Id, ct);
                if (await ConfirmAsync(notice, row, ct)) return;
                // Unknown/gone recipients must yield the bounded batch to newer delivery debt.
                notice.NextAttemptAt = now.AddMinutes(1);
                var unproven = notice.ReasonCode == TaskSupervisionNotice.PointerContentMismatch;
                if (row?.Status == QueuedMessageStatus.Canceled && !unproven)
                {
                    EndCanceled(notice);
                    return;
                }
                var canSend = await CanSendAsync(store, notice, ct);
                if (unproven)
                {
                    // The queue holds one row per notice, so a new send would type nothing. A gone recipient must
                    // not hide why the notice is still open.
                    if (notice.State == TaskSupervisionNoticeState.Pending) notice.ReasonCode = TaskSupervisionNotice.PointerContentMismatch;
                    return;
                }
                if (!canSend) return;
                // Already in the queue, which types it when it can. Another enqueue would only wait for the lock.
                if (row is not null && row.AgentSessionId == notice.RecipientSessionId && row.ContentDigest == notice.Digest)
                    return;
                if (busySessions?.Contains(notice.RecipientSessionId!.Value) == true)
                {
                    unitOfWork.Discard();
                    return;
                }
                try
                {
                    await queue.EnqueueSupervisionNoticeAsync(notice, message => notice.QueueMessageId = message, ct,
                        lockWait: busySessions is null ? null : ScanQueueLockWait);
                    await unitOfWork.SaveAsync(ct);
                    await ConfirmAsync(notice, await store.FindNoticeMessageAsync(notice.Id, ct), ct);
                    notice.NextAttemptAt = now.AddMinutes(1);
                }
                catch (SessionQueueBusyException busy) when (busySessions is not null)
                {
                    // Nothing was written under the lock. Not a failed attempt: no bookkeeping, no backoff.
                    unitOfWork.Discard();
                    busySessions.Add(busy.SessionId);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // The same purpose/queue key is retried after backoff, including post-insert faults.
                    notice.ReasonCode = "queue_enqueue_failed";
                    notice.NextAttemptAt = now.AddMinutes(1);
                }
            });
        if (errors.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors.Count > 1) throw new AggregateException("Supervision items failed after processing the batch", errors);
    }

    internal static void CloseReportWatch(TaskSupervisionNotice notice, DateTime now, string reason,
        bool deliveryImpossible = false)
    {
        notice.ReportWatchClosedAt ??= now;
        notice.ReportWatchCloseReason ??= reason;
        notice.NextReportScanAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        if (!deliveryImpossible) return;
        if (notice.State == TaskSupervisionNoticeState.Pending) notice.State = TaskSupervisionNoticeState.NotApplicable;
        notice.ReasonCode = reason;
        notice.NextAttemptAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
    }

    /// <summary>
    /// CARD-2871: the queue row was canceled without a receipt, so this notice never reaches its recipient. It ends
    /// here and is not queued again. A late report ends Superseded, the state the attention feed keeps showing until
    /// other work replaces the failed task. The other purposes end NotApplicable, which leaves a failure's report
    /// watch open.
    /// </summary>
    private static void EndCanceled(TaskSupervisionNotice notice)
    {
        notice.State = notice.Purpose == TaskSupervisionNoticePurpose.LateFailedParent
            ? TaskSupervisionNoticeState.Superseded : TaskSupervisionNoticeState.NotApplicable;
        notice.ReasonCode = "queue_message_canceled";
        notice.NextAttemptAt = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
    }

    private async Task<bool> ConfirmAsync(TaskSupervisionNotice notice, SessionQueuedMessage? row, CancellationToken ct)
    {
        if (row is null) return false;
        notice.QueueMessageId = row.Id;
        var bytesGone = row is { Status: QueuedMessageStatus.Canceled, DeliveryVerdict: DeliveryVerdict.SpillBodyMissing };
        if (bytesGone) notice.ReasonCode = TaskSupervisionNotice.PointerContentMismatch;
        if (row.DeliveryAttempts == 0 || row.LastDeliveryStartedAt is null
            || row.LastDeliveryGeneration is not { } attempted || notice.RecipientStartedAt is not { } accepted
            || !SessionGeneration.Equal(attempted, accepted)) return false;
        var floor = Math.Max(notice.RecipientFloor, row.LastDeliveryBaselineSequence ?? 0);
        var prompts = await store.ListPromptsAsync(notice.RecipientSessionId, floor, row.LastDeliveryStartedAt!.Value, 256, ct);
        var receipt = Receipt(notice.Body);
        if (receipt is null && row.Body != notice.Body && (receipt = Receipt(row.Body)) is not null)
        {
            // CARD-2871: over the typing limit the queue typed a pointer, so that is what the prompt holds.
            var session = await store.FindSessionAsync(row.AgentSessionId, ct);
            if (row.AgentSessionId != notice.RecipientSessionId
                || !await OwnedSpillPointer.LeadsToAsync(row, notice.Body, notice.Digest, session, ct))
            {
                notice.ReasonCode = TaskSupervisionNotice.PointerContentMismatch;
                return false;
            }
        }
        if (receipt is null)
        {
            if (!bytesGone && notice.ReasonCode == TaskSupervisionNotice.PointerContentMismatch) notice.ReasonCode = null;
            return false;
        }
        notice.State = TaskSupervisionNoticeState.Told;
        notice.ToldAt = receipt.Timestamp ?? receipt.CreatedAt;
        notice.ConfirmingPromptSequence = receipt.Sequence;
        notice.ReasonCode = null;
        return true;

        TranscriptEntry? Receipt(string typed) => prompts.FirstOrDefault(t =>
            PromptSubmissionMatch.IsConfirmedBy(typed, t.Text) && PromptSubmissionMatch.IsCompleteIn(typed, t.Text));
    }

    internal static async Task<bool> SourceCurrentAsync(ITaskSupervisionNoticeStore store, AgentTask task,
        TaskSupervisionNotice notice, CancellationToken ct)
    {
        if (task.Attempt != notice.Attempt || task.DispatchedAt != notice.DispatchedAt
            || task.AgentSessionId != notice.SessionId || task.ParentSessionId != notice.ParentSessionId
            || notice.SessionStartedAt is not { } generation || generation == default || notice.SessionId is not { } sid
            || task.Status != AgentTaskStatus.Failed && notice.Purpose != TaskSupervisionNoticePurpose.CeilingParent)
            return false;
        if (!await store.SessionGenerationCurrentAsync(sid, generation, ct)) return false;
        return !await store.HasNewerTaskAsync(task.Id, task.CreatedAt, sid, task.AgentId, ct);
    }

    internal static async Task<bool> CanSendAsync(ITaskSupervisionNoticeStore store, TaskSupervisionNotice notice, CancellationToken ct)
    {
        if (notice.State != TaskSupervisionNoticeState.Pending) return false;
        var task = await store.FindTaskAsync(notice.TaskId, ct);
        if (task is null || task.Attempt != notice.Attempt || task.DispatchedAt != notice.DispatchedAt
            || task.AgentSessionId != notice.SessionId || task.ParentSessionId != notice.ParentSessionId
            || notice.Purpose == TaskSupervisionNoticePurpose.CeilingParent
                && (task.Status != AgentTaskStatus.Working || !CeilingHoldFacts.Active(task)
                    || task.CeilingHoldEpisodeId != notice.EpisodeId)
            || notice.Purpose != TaskSupervisionNoticePurpose.CeilingParent && task.Status != AgentTaskStatus.Failed)
        {
            notice.State = TaskSupervisionNoticeState.Superseded;
            notice.ReasonCode = "task_attempt_or_episode_changed";
            return false;
        }
        if (notice.SessionStartedAt is not { } sourceGeneration || sourceGeneration == default
            || notice.RecipientStartedAt is null || notice.RecipientSessionId is null)
        {
            notice.ReasonCode = "accepted_identity_unavailable";
            return false;
        }
        if (!await store.SessionExistsAsync(notice.SessionId, ct))
        {
            notice.ReasonCode = "source_session_unavailable";
            return false;
        }
        if (!await SourceCurrentAsync(store, task, notice, ct))
        {
            notice.State = TaskSupervisionNoticeState.Superseded;
            notice.ReasonCode = "source_generation_or_owner_changed";
            return false;
        }
        var recipient = await store.FindSessionAsync(notice.RecipientSessionId!.Value, ct);
        if (recipient is null) { notice.ReasonCode = "recipient_unavailable"; return false; }
        if (recipient.StartedAt != notice.RecipientStartedAt)
        {
            notice.State = TaskSupervisionNoticeState.Superseded;
            notice.ReasonCode = "recipient_generation_changed";
            return false;
        }
        if (recipient.Status != SessionStatus.Running || recipient.EndedAt is not null)
        {
            // A missing parent remains unresolved; it is never silently redirected.
            notice.ReasonCode = "recipient_not_running";
            if (notice.Purpose == TaskSupervisionNoticePurpose.FailureDelegate && recipient.EndedAt is not null)
                notice.State = TaskSupervisionNoticeState.NotApplicable;
            return false;
        }
        return true;
    }
}
