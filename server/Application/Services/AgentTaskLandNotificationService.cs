using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Durable handoff and transcript-only receipt. All typing belongs to the existing queue.</summary>
public sealed class AgentTaskLandNotificationService(ILandNotificationStore store, IUnitOfWork uow, SessionMessageQueueService messages,
    CompletionNoteFlushQueue flushes, AgentSessionRuntime runtime, TimeProvider clock, LandDeliveryBoundary? boundary = null,
    IOptions<SupervisionSettings>? supervision = null,
    IAgentReportStore? reports = null, CheckCompactionBoundary? compactionBoundary = null,
    LandReceiptScanCache? scanCache = null)
{
    /// <summary>
    /// Kinds whose keyed row is also the caller's completion note: task-root conversation key,
    /// completion-note stamp. <see cref="LandNotificationKind.TaskCompletion"/> is CARD-0527's commit-outcome
    /// note and, when it carries a snapshot, the CARD-0544 D-9 obligation (<see cref="TaskCompletionNotification.HasSnapshot"/>).
    /// </summary>
    internal static bool IsCompletionNoteKind(LandNotificationKind kind) =>
        kind is LandNotificationKind.DeliveryFailure or LandNotificationKind.TaskCompletion;

    /// <summary>
    /// CARD-0747. LastErrorCode of a terminal note settled <see cref="LandNotificationState.LegacyUnverified"/>
    /// because its outcome committed more than <c>LandNoteReceiptExpiryDays</c> ago without a receipt.
    /// </summary>
    public const string ReceiptExpiredCode = "receipt_expired_aged";

    /// <summary>
    /// CARD-0747. LastErrorCode of a Held snapshot settled <see cref="LandNotificationState.NotRequired"/>
    /// before typing because its land request already has a terminal outcome.
    /// </summary>
    public const string HeldSupersededCode = "held_superseded_by_terminal_outcome";

    private static bool IsTaskEnd(AgentTaskLandNotification note) =>
        !note.IsLegacy && (note.Kind == LandNotificationKind.DeliveryFailure || TaskCompletionNotification.HasSnapshot(note));

    private int MaxAttempts() => Math.Max(1,
        (supervision?.Value ?? new SupervisionSettings()).DeliveryVerification.MaxDeliveryAttempts);

    private static bool Actionable(SessionQueuedMessage row, int maxAttempts)
    {
        if (row.Status == QueuedMessageStatus.Canceled)
            return false;
        if (row.Status == QueuedMessageStatus.Pending && row.DeliveryAttempts >= maxAttempts)
            return false;
        if (row.Status == QueuedMessageStatus.Sent)
            return row.DeliveryVerdict is null;
        return row.Status == QueuedMessageStatus.Pending;
    }

    /// <summary>
    /// CARD-1705: how long one hosted scan waits for a caller's queue lock before leaving that
    /// caller's notices for the next scan.
    /// </summary>
    internal static readonly TimeSpan ScanQueueLockWait = TimeSpan.FromSeconds(1);

    /// <param name="busySessions">
    /// CARD-1705: set by the hosted scan only. Its enqueue waits at most <see cref="ScanQueueLockWait"/>
    /// for the caller's queue lock; a caller whose lock is still held joins this set, and its notices
    /// in the same scan are skipped unchanged, so they keep their order and retry on the next scan.
    /// Producers pass null and wait for the lock as before.
    /// </param>
    /// <param name="transcriptPullsThisPass">
    /// CARD-1773: set by the hosted scan only. The first note that needs a transcript for a session
    /// pulls it; later notes of that session in the same pass read the store. A direct reconcile
    /// passes null and pulls every time.
    /// </param>
    public async Task ReconcileAsync(Guid id, CancellationToken ct, ISet<Guid>? busySessions = null,
        ISet<Guid>? transcriptPullsThisPass = null)
    {
        var note = await store.LoadNoteAsync(id, ct);
        if (note.State is LandNotificationState.Confirmed or LandNotificationState.NotRequired
            or LandNotificationState.LegacyUnverified or LandNotificationState.Canceled)
        {
            scanCache?.Invalidate(note.Id);
            return;
        }
        if (note.Kind == LandNotificationKind.ProviderInputWait && note.ReplyTo != AgentTaskReplyTo.Session)
        {
            note.State = note.ReplyTo == AgentTaskReplyTo.None ? LandNotificationState.NotRequired : LandNotificationState.DestinationUnavailable;
            await uow.SaveAsync(ct);
            return;
        }
        var now = clock.GetUtcNow().UtcDateTime;
        // CARD-0747: an aged terminal note settles here instead of being typed weeks late.
        if (await ExpireOnReconcileAsync(note, now, busySessions, ct)) return;
        if (note.IsLegacy && note.QueueMessageId is null) return; // Historical evidence never creates a new submission.
        if (note.QueueMessageId is null && note.NextAttemptAt > now) return;
        (LandReceiptScanCache.Context Context, LandReceiptScanCache.StateStamp? Before, LandReceiptScanCache.StateStamp? After,
            bool Matched, long? CompletedAt)? negative = null;
        try
        {
            note.ConcurrencyToken = Guid.NewGuid();
            // CARD-1121 A-1: the one destination SELECT also projects the status and generation the
            // receipt scan cache binds; it adds no command.
            var destination = note.ParentSessionId is Guid parent
                ? await store.SessionScanByIdAsync(parent, ct)
                : null;
            if (note.ParentSessionId is not Guid session || destination is null)
            {
                note.State = LandNotificationState.DestinationUnavailable;
                note.LastErrorCode = "destination_unavailable";
                note.LastErrorAt = now;
                note.NextAttemptAt = now.AddMinutes(5);
                await uow.SaveAsync(ct);
                return;
            }
            var end = IsTaskEnd(note);

            // C488: the create and relink sites below wake once. A row already linked at the
            // start of this pass is the lost-wakeup case and must not be counted twice.
            var linkedBeforeThisPass = note.QueueMessageId is not null;
            // The producer can commit and deliver the keyed row before this outbox links it.
            // Recover that evidence even if the caller has since stopped; status gates new input only.
            if (note.QueueMessageId is null)
            {
                var existing = await store.MessageBySourceNotificationAsync(note.Id, ct);
                // One rule for an acknowledged page, whether or not the link to its message was saved.
                if (existing is not null && await PageReceiptAsync(note, existing, ct))
                {
                    await SettleByPageAsync(note, existing, ct);
                    return;
                }
                // A lost acknowledgement may still name the old row. Recover its
                // identity first, even if Fresh already picked the next session.
                if (end && existing?.AgentSessionId != session && destination.Status is SessionStatus.Stopped or SessionStatus.Failed
                    && await store.StandingSuccessorAsync(session, ct) is Guid successor)
                    session = successor;
                if (existing is not null)
                {
                    // Fresh can move the keyed outcome before this link commits. Only the
                    // caller's standing successor qualifies. ReceiptScanTarget still owns proof.
                    var movedOutcome = note.Kind == LandNotificationKind.Outcome && existing.AgentSessionId != session;
                    if (existing.ContentDigest != note.ContentDigest
                        || existing.AgentSessionId != session && (!movedOutcome
                            || await store.StandingSuccessorAsync(session, ct) != existing.AgentSessionId))
                        throw new ConflictException("Land notification identity has a different destination or payload.");
                    note.QueueMessageId = existing.Id;
                    note.EnqueuedAt = existing.CreatedAt;
                    note.State = LandNotificationState.AwaitingReceipt;
                    note.LastErrorCode = null;
                    if (IsCompletionNoteKind(note.Kind) && note.Kind != LandNotificationKind.LegacyCheckNote)
                        await store.StampCompletionAsync(note.TaskId, note.ContentDigest, existing.CreatedAt, ct);
                    await uow.SaveAsync(ct);
                    // CARD-0481 F3 recovers a producer-committed row here; CARD-0550 observes the
                    // durable link through the same reuse boundary as keyed EnqueueAsync.
                    if (boundary is not null)
                        await boundary.ReachedAsync("queue-existing-key", note.TaskId, existing.Id, ct);
                    // RetryPending was outside expiry until the link committed. Never wake an aged outcome.
                    if (movedOutcome && await ExpireOnReconcileAsync(note, now, busySessions, ct)) return;
                    if (Actionable(existing, MaxAttempts()) && boundary?.DropWakeup("completion", note.Id) != true)
                        flushes.TryEnqueue(existing.AgentSessionId);
                }
            }
            if (note.QueueMessageId is null)
            {
                // CARD-0747: a Held snapshot taken before the request's terminal outcome is not news.
                if (note.Kind == LandNotificationKind.Held && await RequestTerminalAsync(note, ct))
                {
                    await SettleHeldSupersededAsync(note, now, ct);
                    return;
                }
                var current = end ? await store.CurrentEndAsync(note.Id, ct) : null;
                if (end && current is null)
                {
                    messages.CloseObsoleteEnd(note, now);
                    await uow.SaveAsync(ct);
                    return;
                }
                // An unattempted completion belongs in the movable queue even while stopped.
                var destinationStatus = end ? destination.Status : await store.SessionStatusByIdAsync(session, ct);
                if (!end && destinationStatus is SessionStatus.Stopped or SessionStatus.Failed)
                {
                    note.State = LandNotificationState.DestinationUnavailable;
                    note.LastErrorCode = "destination_" + destinationStatus.ToString().ToLowerInvariant();
                    note.LastErrorAt = now;
                    note.NextAttemptAt = now.AddMinutes(5);
                    await uow.SaveAsync(ct);
                    return;
                }
                // CARD-0544 D-9: a Completion enqueues its immutable snapshot rendering — header and
                // hold deadline fixed at settlement — after making sure the report it points at is
                // the snapshot's raw result, never whatever the task row holds now.
                TaskCompletionNotification.Snapshot? completion = null;
                if (TaskCompletionNotification.HasSnapshot(note))
                {
                    completion = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson);
                    var unresolved = completion is null ? "completion_snapshot_invalid"
                        : await EnsureSnapshotReportAsync(completion, ct);
                    if (unresolved is not null)
                    {
                        note.State = LandNotificationState.RetryPending;
                        note.LastErrorCode = unresolved;
                        note.LastErrorAt = now;
                        note.EnqueueAttempts++;
                        note.NextAttemptAt = now.AddSeconds(RetrySeconds(note.EnqueueAttempts));
                        await uow.SaveAsync(ct);
                        return;
                    }
                }
                if (busySessions?.Contains(session) == true)
                {
                    uow.Discard();
                    return;
                }
                if (boundary is not null) await boundary.ReachedAsync("before-enqueue", note.TaskId, note.Id, ct);
                if (note.Kind == LandNotificationKind.LegacyCheckNote && compactionBoundary is not null)
                    await compactionBoundary.ReachedAsync("before-note-enqueue", note.Id, ct);
                note.EnqueueAttempts++;
                var legacyCheck = note.Kind == LandNotificationKind.LegacyCheckNote;
                var conversationKey = legacyCheck
                    ? $"check:{note.TaskId:N}"
                    : IsCompletionNoteKind(note.Kind)
                    ? $"task:{current?.RootTaskId ?? await store.RootTaskIdByIdAsync(note.TaskId, ct):N}"
                    : note.Kind == LandNotificationKind.ProviderInputWait ? $"provider-wait:{note.Id:N}" : $"land:{note.Id:N}";
                var header = completion?.NoteHeader ?? (current?.FailureReason is string reason
                    ? TaskCompletionNotification.FailureHeader(note.Body, reason) : note.Body.Split('\n')[0]);
                await messages.EnqueueAsync(session, note.Body, MessageSendMode.WhenIdle, ct,
                    legacyCheck ? QueuedMessageOrigin.Check : QueuedMessageOrigin.Delegation, conversationKey, note.TaskId, note.ContentDigest,
                    header, onCreated: message => note.QueueMessageId = message,
                    deliverIfIdle: false, sourceLandNotificationId: note.Id,
                    afterLandQueueInsert: boundary is null ? null : (queueId, token) => boundary.ReachedAsync("queue-inserted", note.TaskId, queueId, token),
                    holdUntil: completion is { DistillRequested: true, DistillMode: OutputDistillerMode.Apply } ? completion.DistillDeadlineAt : null,
                    lockWait: busySessions is null ? null : ScanQueueLockWait);
                // This outbox kind is also the caller's completion note. Preserve the
                // check-suppression stamp, including recovery after a lost insert acknowledgement.
                if (IsCompletionNoteKind(note.Kind) && note.Kind != LandNotificationKind.LegacyCheckNote)
                    await store.StampCompletionAsync(note.TaskId, note.ContentDigest, now, ct);
                note.EnqueuedAt = now;
                note.State = LandNotificationState.AwaitingReceipt;
                note.LastErrorCode = null;
                await uow.SaveAsync(ct);
                var created = note.QueueMessageId is Guid createdId
                    ? await store.MessageByIdAsync(createdId, ct)
                    : throw new InvalidOperationException("Sequence contains no elements.");
                if (boundary is not null)
                    await boundary.ReachedAsync("queue-committed-before-wakeup", note.TaskId, created.Id, ct);
                if (Actionable(created, MaxAttempts()) && boundary?.DropWakeup("completion", note.Id) != true)
                    flushes.TryEnqueue(session);
            }
            var row = note.QueueMessageId is Guid queuedId
                ? await store.MessageOrDefaultByIdAsync(queuedId, ct)
                : null;
            if (row is null)
            {
                note.LastErrorCode = "keyed_queue_row_missing";
                note.LastErrorAt = now;
                await uow.SaveAsync(ct);
                return; // Never replace a previously authoritative attempted/parked row.
            }
            if (note.Kind == LandNotificationKind.ProviderInputWait
                && (row.AgentSessionId != session || row.ContentDigest != note.ContentDigest))
            {
                note.LastErrorCode = "provider_wait_queue_identity_mismatch";
                note.LastErrorAt = now;
                await uow.SaveAsync(ct);
                return;
            }
            if (await PageReceiptAsync(note, row, ct))
            {
                await SettleByPageAsync(note, row, ct);
                return;
            }
            // CARD-0747: a completion row carried to a successor session was delivered there.
            var carried = ReceiptScanTarget.FollowsCarriedCompletion(note, row)
                || end && row.Status == QueuedMessageStatus.Pending && row.DeliveryAttempts == 0
                    && row.AgentSessionId != session && row.SourceLandNotificationId == note.Id && row.ContentDigest == note.ContentDigest
                ? await store.SessionScanByIdAsync(row.AgentSessionId, ct)
                : null;
            var deliveredTo = carried is null ? session : row.AgentSessionId;
            if (TaskCompletionNotification.HasSnapshot(note)
                && (row.AgentSessionId != deliveredTo || row.ContentDigest != note.ContentDigest
                    || row.SourceLandNotificationId != note.Id))
            {
                note.LastErrorCode = "completion_queue_identity_mismatch";
                note.LastErrorAt = now;
                await uow.SaveAsync(ct);
                return;
            }
            if (row.Status == QueuedMessageStatus.Canceled)
            {
                // CARD-1773. Canceled is terminal. A later prompt must not confirm the note.
                note.State = LandNotificationState.Canceled;
                note.LastErrorCode = "queue_canceled_unconfirmed";
                await uow.SaveAsync(ct);
                return;
            }
            if (end && linkedBeforeThisPass && row.Status == QueuedMessageStatus.Pending
                && row.DeliveryAttempts == 0 && await store.CurrentEndAsync(note.Id, ct) is null)
            {
                if (await messages.CancelPendingIfUntypedAsync(row.AgentSessionId, row.Id, ct,
                        busySessions is null ? null : ScanQueueLockWait))
                {
                    messages.CloseObsoleteEnd(note, now);
                    await uow.SaveAsync(ct);
                    flushes.TryEnqueue(row.AgentSessionId);
                }
                else uow.Discard();
                return;
            }
            // Fresh can commit after the producer chose its destination but before
            // the insert. Follow the row's actual session on every later scan.
            if (end && linkedBeforeThisPass && row.Status == QueuedMessageStatus.Pending && row.DeliveryAttempts == 0
                && row.AgentSessionId == deliveredTo && row.SourceLandNotificationId == note.Id && row.ContentDigest == note.ContentDigest
                && (carried ?? destination).Status is SessionStatus.Stopped or SessionStatus.Failed
                && await store.StandingSuccessorAsync(deliveredTo, ct) is Guid next)
            {
                if (!await messages.CarryPendingCompletionAsync(row, next, ct))
                {
                    uow.Discard();
                    return;
                }
                deliveredTo = next;
            }
            if (note.Kind == LandNotificationKind.Held && row.Status == QueuedMessageStatus.Pending
                && row.DeliveryAttempts == 0 && await RequestTerminalAsync(note, ct))
            {
                // CARD-0747: never typed and already superseded. A row the queue took first stays.
                if (await messages.CancelPendingIfUntypedAsync(row.AgentSessionId, row.Id, ct,
                        busySessions is null ? null : ScanQueueLockWait))
                    await SettleHeldSupersededAsync(note, now, ct);
                else
                    uow.Discard();
                return;
            }
            // C488: the 5s scan is the second recovery path after a wakeup lost once the row
            // had committed. DeliveryAttempts == 0 is the CARD-1892 guard: a claimed attempt
            // is Sent with a charge and is never retyped from this wake.
            if (linkedBeforeThisPass
                && row.Status == QueuedMessageStatus.Pending
                && row.DeliveryAttempts == 0
                && (row.HoldUntil is null || row.HoldUntil <= now)
                && boundary?.DropWakeup("completion", note.Id) != true)
                flushes.TryEnqueue(deliveredTo);
            if (row.DeliveryVerdict == DeliveryVerdict.Truncated)
                note.LastErrorCode = "queue_truncated_unconfirmed";
            else if (row.DeliveryVerdict == DeliveryVerdict.Mismatched)
                note.LastErrorCode = "queue_mismatched_unconfirmed";
            else if (row.Status == QueuedMessageStatus.Pending && row.DeliveryAttempts >= Math.Max(1,
                (supervision?.Value ?? new SupervisionSettings()).DeliveryVerification.MaxDeliveryAttempts))
                note.LastErrorCode = "queue_parked_unconfirmed";
            // CARD-0544 D-9: a Completion may legitimately be rendered (distilled, shrunk, batched,
            // spilled); its receipt compares the committed wire rendering instead of the raw Body.
            // Other kinds keep the immutable body, including when the queue typed its owned
            // spill pointer: that is the receipt when the pointer leads to those bytes (CARD-2880).
            var expected = note.Body;
            TaskCompletionNotification.Delivery? rendering = null;
            if (TaskCompletionNotification.HasSnapshot(note))
            {
                rendering = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson);
                if (rendering is null)
                {
                    if (row.DeliveryAttempts > 0)
                    {
                        note.LastErrorCode = "completion_rendering_unrecorded";
                        note.LastErrorAt = now;
                        await uow.SaveAsync(ct);
                        return;
                    }
                }
                else if (!rendering.MemberQueueIds.Contains(row.Id))
                {
                    note.LastErrorCode = "completion_rendering_membership_mismatch";
                    note.LastErrorAt = now;
                    await uow.SaveAsync(ct);
                    return;
                }
                else
                    expected = rendering.WireText;
            }
            else if (row.Body != note.Body)
            {
                if (OwnedSpillPointer.Is(row) || FailurePointer(note, row))
                {
                    // The file lies with the session the row was typed to, and that must be the session scanned below:
                    // the note's own, or the one a new conversation of the standing agent carried the row to.
                    // Its folder is read only when the row no longer holds the text.
                    var leads = (row.AgentSessionId == deliveredTo || ReceiptScanTarget.FollowsQueueDestination(note, row, row.Body))
                        && await PointerContentAsync(note, row, ct) == OwnedSpillPointer.FileContent.Same;
                    if (!leads)
                    {
                        note.LastErrorCode = "queue_pointer_content_mismatch";
                        note.LastErrorAt = now;
                        await uow.SaveAsync(ct);
                        return;
                    }
                    if (note.LastErrorCode == "queue_pointer_content_mismatch") note.LastErrorCode = null;
                    expected = row.Body;
                }
                else note.LastErrorCode = "queue_payload_changed_unconfirmed";
            }
            if (row.DeliveryAttempts > 0)
            {
                if (TaskCompletionNotification.HasSnapshot(note) && row.LastDeliveryGeneration is null)
                {
                    note.LastErrorCode = "completion_delivery_generation_unknown";
                    note.LastErrorAt = now;
                    await uow.SaveAsync(ct);
                    return;
                }
                // A parked delegate's caller may restart while delivery is uncertain. A
                // prompt from that replacement generation cannot discharge the old attempt.
                if (note.Kind == LandNotificationKind.ProviderInputWait
                    && (row.LastDeliveryGeneration is not DateTime providerGeneration || !SessionGeneration.Equal(providerGeneration, destination.StartedAt)))
                {
                    note.LastErrorCode = "provider_wait_delivery_generation_unknown_or_changed";
                    note.LastErrorAt = now;
                    await uow.SaveAsync(ct);
                    return;
                }
                if (note.Kind == LandNotificationKind.TaskCompletion && row.LastDeliveryGeneration is DateTime deliveredGeneration
                    && (carried?.StartedAt ?? await store.SessionStartedAtByIdAsync(session, ct)) != deliveredGeneration)
                {
                    note.LastErrorCode = "completion_delivery_generation_changed";
                    note.LastErrorAt = now;
                    await uow.SaveAsync(ct);
                    return;
                }
                // CARD-1157 D-1/D-3: a whitelisted keyed row is scanned on the session it was sent
                // to, when that session's row exists. Any other shape scans the parent with no added
                // command. Only a receipt found on the scanned session confirms.
                var scanSession = session;
                var scanStatus = destination.Status;
                var scanStartedAt = destination.StartedAt;
                if (ReceiptScanTarget.FollowsQueueDestination(note, row, expected))
                {
                    var followed = await store.SessionScanByIdAsync(row.AgentSessionId, ct);
                    if (followed is not null)
                        (scanSession, scanStatus, scanStartedAt) = (row.AgentSessionId, followed.Status, followed.StartedAt);
                }
                else if (carried is not null)
                    (scanSession, scanStatus, scanStartedAt) = (row.AgentSessionId, carried.Status, carried.StartedAt);
                // CARD-1121: only a whitelisted shape bound to a terminal scanned session gets a scan
                // context, and its proof names the session the scan reads (CARD-1157 D-4). Every
                // other note keeps today's catch-up and scan.
                var scan = ReceiptScanContext(note, row, scanStatus, expected);
                if (scan is not null && scanSession != session) scan = scan with { ScanSessionId = scanSession };
                LandReceiptScanCache.StateStamp? current = null;
                // CARD-1773. One catch-up pull per session per hosted pass. Add before the await so a
                // thrown pull still bounds the rest of the pass. A direct reconcile passes null and pulls.
                var pullThisNote = transcriptPullsThisPass is null || transcriptPullsThisPass.Add(scanSession);
                if (scan is null)
                {
                    if (pullThisNote)
                        await runtime.CatchUpTranscriptAsync(scanSession, ct);
                }
                else if (pullThisNote)
                    current = ReceiptStamp(await runtime.CatchUpForReceiptAsync(scanSession,
                        scanStatus is SessionStatus.Stopped or SessionStatus.Failed, ct), scanStartedAt);
                else
                    current = ReceiptStamp(await runtime.ObserveReceiptStateAsync(scanSession, ct), scanStartedAt);
                // CARD-0641 D-2 kinds, destination and delivery floor: LandNoteReceipt, shared with
                // the CARD-0650 watchdog's read-only note-debt check.
                if (row.LastDeliveryBaselineSequence is null && row.LastDeliveryStartedAt is null) return;
                ReceiptPrompt? evidence = null;
                // A proof omits exactly this one SELECT; the pull above, the bookkeeping and the
                // final UPDATE below run on a hit as on a miss.
                if (scan is null || current is null || !scanCache!.TryReuse(scan, current, out _))
                {
                    LandReceiptScanCache.StateStamp? before = null;
                    if (scan is not null)
                    {
                        if (boundary is not null) await boundary.ReachedAsync("receipt-scan-before-stamp", note.TaskId, note.Id, ct);
                        before = ReceiptStamp(await runtime.ObserveReceiptStateAsync(scanSession, ct), scanStartedAt);
                    }
                    evidence = await store.FindReceiptAsync(scanSession, note, row, expected,
                        (supervision?.Value ?? new SupervisionSettings()).DeliveryVerification.UnobservableBaselineConfirmClockToleranceSeconds, ct);
                    if (scan is not null)
                    {
                        // A certificate needs the same committed state on both sides of a scan that
                        // ran to exhaustion; it is published only after the final save below.
                        var matched = evidence is not null;
                        var completedAt = scanCache!.TryGetTimestamp();
                        LandReceiptScanCache.StateStamp? after = null;
                        if (!matched)
                        {
                            if (boundary is not null) await boundary.ReachedAsync("receipt-scan-exhausted", note.TaskId, note.Id, ct);
                            after = ReceiptStamp(await runtime.ObserveReceiptStateAsync(scanSession, ct), scanStartedAt);
                        }
                        // A-2/W-5: only this pass's catch-up stamp, unchanged at the before-stamp, can be
                        // certified. A NeedsReload persist (a 23505 recovered by a reseed), a retained
                        // failure or a commit after catch-up publishes nothing; the next pass rescans.
                        if (current is not null && before == current)
                            negative = (scan, before, after, matched, completedAt);
                        else
                            scanCache!.RecordRefusal("certificate:CatchUp");
                    }
                }
                // A pointer prompt proves receipt of the pointer only; the referenced file must still
                // hold exactly the content that was spilled behind it.
                if (evidence is not null && rendering?.SpillPath is { } spillPath
                    && !await FileHasSha256Async(spillPath, rendering.SpillSha256, ct))
                {
                    note.LastErrorCode = "completion_pointer_content_mismatch";
                    note.LastErrorAt = now;
                    evidence = null;
                }
                if (evidence is { } hit)
                {
                    if (boundary is not null) await boundary.ReachedAsync("receipt-before-save", note.TaskId, note.Id, ct);
                    if (note.Kind == LandNotificationKind.ProviderInputWait)
                    {
                        var receiptGeneration = await store.SessionStartedAtOrDefaultByIdAsync(session, ct);
                        if (row.LastDeliveryGeneration is not DateTime attempted || receiptGeneration is not DateTime generation
                            || !SessionGeneration.Equal(attempted, generation)) return;
                    }
                    note.ConfirmedAt = now;
                    note.ConfirmingPromptSequence = hit.Sequence;
                    note.State = LandNotificationState.Confirmed;
                    note.LastErrorCode = null;
                }
            }
            await uow.SaveAsync(ct);
            if (scanCache is null) return;
            if (note.State == LandNotificationState.Confirmed)
                scanCache.Invalidate(note.Id);
            else if (negative is { } certificate)
            {
                if (boundary is not null) await boundary.ReachedAsync("receipt-scan-before-certificate", note.TaskId, note.Id, ct);
                scanCache.Publish(certificate.Context, certificate.Before, certificate.After, certificate.Matched,
                    saveCompleted: true, certificate.CompletedAt);
            }
        }
        catch (SessionQueueBusyException busy) when (busySessions is not null)
        {
            // Nothing was written under the lock. Not a failed attempt: no bookkeeping, no backoff.
            uow.Discard();
            busySessions.Add(busy.SessionId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An insert can have committed even when its acknowledgement failed. Keep its key.
            uow.Discard();
            note = await store.LoadNoteAsync(id, ct);
            if (note.ConfirmedAt is not null) return;
            note.EnqueueAttempts++;
            note.ConcurrencyToken = Guid.NewGuid();
            note.State = note.QueueMessageId is null ? LandNotificationState.RetryPending : LandNotificationState.AwaitingReceipt;
            note.LastErrorCode = "notification_reconcile_failed:" + ex.GetType().Name;
            note.LastErrorAt = now;
            note.NextAttemptAt = now.AddSeconds(RetrySeconds(note.EnqueueAttempts));
            await uow.SaveAsync(ct);
        }
    }

    /// <summary>CARD-0747. What <see cref="ExpireAgedAsync"/> did, or would do, with one note.</summary>
    public enum ExpiryOutcome { NotAged, NotOpen, NonTerminal, TypedPending, ReceiptPresent, Changed, WouldSettle, Settled }

    /// <summary>
    /// CARD-0747 operator sweep. Applies the aged-note rule to one note created at or before
    /// <paramref name="cutoff"/>. Without <paramref name="apply"/> it only classifies and writes nothing.
    /// </summary>
    public async Task<(ExpiryOutcome Outcome, LandNotificationKind Kind, LandNotificationState State)> ExpireAgedAsync(
        Guid id, DateTime cutoff, bool apply, CancellationToken ct)
    {
        var note = await store.LoadNoteAsync(id, ct);
        var (kind, state) = (note.Kind, note.State);
        var outcome = await ExpireCoreAsync(note, cutoff, clock.GetUtcNow().UtcDateTime, apply, null, ct);
        return (outcome, kind, state);
    }

    private async Task<bool> ExpireOnReconcileAsync(AgentTaskLandNotification note, DateTime now, ISet<Guid>? busySessions,
        CancellationToken ct)
    {
        var days = (supervision?.Value ?? new SupervisionSettings()).DeliveryVerification.LandNoteReceiptExpiryDays;
        if (days <= 0) return false;
        try
        {
            var outcome = await ExpireCoreAsync(note, now.AddDays(-days), now, apply: true,
                busySessions is null ? null : ScanQueueLockWait, ct);
            if (outcome == ExpiryOutcome.Changed) uow.Discard();
            return outcome is ExpiryOutcome.Settled or ExpiryOutcome.Changed;
        }
        catch (SessionQueueBusyException busy) when (busySessions is not null)
        {
            uow.Discard();
            busySessions.Add(busy.SessionId);
            return true;
        }
    }

    /// <summary>
    /// Settles an open terminal note whose outcome committed at or before <paramref name="cutoff"/>.
    /// A never-typed Pending row is canceled under the queue lock first; a row typed once and still
    /// Pending is the queue's to finish, so that note is left alone.
    /// </summary>
    private async Task<ExpiryOutcome> ExpireCoreAsync(AgentTaskLandNotification note, DateTime cutoff, DateTime now, bool apply,
        TimeSpan? lockWait, CancellationToken ct)
    {
        if (note.CreatedAt > cutoff) return ExpiryOutcome.NotAged;
        if (note.State is not (LandNotificationState.AwaitingReceipt or LandNotificationState.DestinationUnavailable))
            return ExpiryOutcome.NotOpen;
        if (!await IsTerminalAsync(note, ct)) return ExpiryOutcome.NonTerminal;
        var row = note.QueueMessageId is Guid queued
            ? await store.MessageOrDefaultByIdAsync(queued, ct)
            : await store.MessageBySourceNotificationAsync(note.Id, ct);
        if (row is { Status: QueuedMessageStatus.Pending, DeliveryAttempts: > 0 }) return ExpiryOutcome.TypedPending;
        // A typed row whose receipt is already stored is confirmed by the ordinary reconcile, not expired.
        if (row is { Status: QueuedMessageStatus.Sent }
            && (await PageReceiptAsync(note, row, ct) || await HasStoredReceiptAsync(note, row, ct)))
            return ExpiryOutcome.ReceiptPresent;
        if (!apply) return ExpiryOutcome.WouldSettle;
        if (row is { Status: QueuedMessageStatus.Pending }
            && !await messages.CancelPendingIfUntypedAsync(row.AgentSessionId, row.Id, ct, lockWait))
            return ExpiryOutcome.Changed;
        note.State = LandNotificationState.LegacyUnverified;
        note.LastErrorCode = ReceiptExpiredCode;
        note.LastErrorAt = now;
        note.ConcurrencyToken = Guid.NewGuid();
        await uow.SaveAsync(ct);
        scanCache?.Invalidate(note.Id);
        return ExpiryOutcome.Settled;
    }

    /// <summary>
    /// Looks for an already committed prompt on the session that owns the receipt. A carried
    /// completion must use its new destination, just as it does during ordinary reconciliation.
    /// CARD-2880: a prompt with the row's own pointer counts only when the pointer leads to the note's text. When the
    /// file cannot be read just now, the note is kept and asked again.
    /// </summary>
    private async Task<bool> HasStoredReceiptAsync(AgentTaskLandNotification note, SessionQueuedMessage row, CancellationToken ct)
    {
        if (row.LastDeliveryBaselineSequence is null && row.LastDeliveryStartedAt is null) return false;
        var target = ReceiptScanTarget.FollowsCarriedCompletion(note, row)
            || ReceiptScanTarget.FollowsQueueDestination(note, row, OwnedSpillPointer.Is(row) ? row.Body : note.Body)
            ? row.AgentSessionId : note.ParentSessionId;
        if (target is not Guid session || session == Guid.Empty) return false;
        var tolerance = (supervision?.Value ?? new SupervisionSettings()).DeliveryVerification.UnobservableBaselineConfirmClockToleranceSeconds;
        var expected = new HashSet<string>(StringComparer.Ordinal) { note.Body, row.Body };
        var ownPointer = row.Body != note.Body && (OwnedSpillPointer.Is(row) || FailurePointer(note, row));
        if (TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson) is { } rendering)
        {
            expected.Add(rendering.WireText);
            ownPointer &= rendering.WireText != row.Body;
        }
        foreach (var text in expected)
        {
            if (await store.FindReceiptAsync(session, note, row, text, tolerance, ct) is null) continue;
            if (!ownPointer || text != row.Body) return true;
            if (row.AgentSessionId == session && await PointerContentAsync(note, row, ct)
                is OwnedSpillPointer.FileContent.Same or OwnedSpillPointer.FileContent.Unknown) return true;
        }
        return false;
    }

    /// <summary>
    /// CARD-2955. True when the recipient fetched the note's message as an inbox page and acknowledged it. Only that
    /// acknowledgement leaves a message Sent and Delivered with no delivery attempt and no start of one; a page that was
    /// only fetched leaves it Pending. The message must be this note's, with its text. Its reader must be the note's
    /// session or a session of the same standing agent, to which a new conversation carried the message: that stays true
    /// when the agent has meanwhile started another conversation. A parked delegate's question is never settled by a page.
    /// </summary>
    private async Task<bool> PageReceiptAsync(AgentTaskLandNotification note, SessionQueuedMessage row, CancellationToken ct)
    {
        if (row is not { Status: QueuedMessageStatus.Sent, DeliveryAttempts: 0, LastDeliveryStartedAt: null,
                LastDeliveryBaselineSequence: null, DeliveryVerdict: DeliveryVerdict.Delivered, DeliveryVerdictAt: not null }
            || note.Kind == LandNotificationKind.ProviderInputWait
            || note.ParentSessionId is not Guid parent
            || row.SourceLandNotificationId != note.Id
            || !string.Equals(row.ContentDigest, note.ContentDigest, StringComparison.Ordinal))
            return false;
        // The server itself may shorten a completion with a snapshot; its message keeps the note's digest.
        if (!TaskCompletionNotification.HasSnapshot(note)
            && !string.Equals(row.RemoteSpillBody ?? row.Body, note.Body, StringComparison.Ordinal))
            return false;
        return row.AgentSessionId == parent || await store.SameStandingAgentAsync(parent, row.AgentSessionId, ct);
    }

    private async Task SettleByPageAsync(AgentTaskLandNotification note, SessionQueuedMessage row, CancellationToken ct)
    {
        if (note.QueueMessageId is null)
        {
            note.QueueMessageId = row.Id;
            note.EnqueuedAt = row.CreatedAt;
            if (IsCompletionNoteKind(note.Kind) && note.Kind != LandNotificationKind.LegacyCheckNote)
                await store.StampCompletionAsync(note.TaskId, note.ContentDigest, row.CreatedAt, ct);
        }
        note.ConfirmedAt = row.DeliveryVerdictAt;
        note.CollectedBySessionId = row.AgentSessionId;
        note.State = LandNotificationState.Confirmed;
        note.LastErrorCode = null;
        await uow.SaveAsync(ct);
        scanCache?.Invalidate(note.Id);
    }

    private static bool FailurePointer(AgentTaskLandNotification note, SessionQueuedMessage row) =>
        note.Kind == LandNotificationKind.DeliveryFailure
        && row.Body.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal);

    // CARD-2884. Old and new servers stamp all members with the same attempt and
    // wire. Rebuild the exact ordered file from the keyed notes, without parsing
    // delimiters in user text. The path may belong to any one of those members.
    private async Task<OwnedSpillPointer.FileContent> PointerContentAsync(
        AgentTaskLandNotification note, SessionQueuedMessage row, CancellationToken ct)
    {
        var owner = row;
        var body = note.Body;
        var digest = note.ContentDigest;
        if (FailurePointer(note, row))
        {
            var members = await store.ListSpillMembersAsync(row.AgentSessionId, row.Body, ct);
            var texts = new List<string>(members.Count);
            SpillNoteMember? file = null;
            var found = false;
            foreach (var member in members)
            {
                var queue = member.Row;
                var source = member.Note;
                if (source is null || !IsCompletionNoteKind(source.Kind)
                    || queue.SourceTaskId != source.TaskId || queue.ContentDigest != source.ContentDigest
                    || source.QueueMessageId is Guid id && id != queue.Id
                    || queue.Origin != QueuedMessageOrigin.Delegation || queue.DeliveryAttempts <= 0
                    || queue.Status != QueuedMessageStatus.Sent || !ChannelPromptCorrelation.SameDeliveredBatch(row, queue))
                    return OwnedSpillPointer.FileContent.Different;
                if (queue.Id == row.Id && source.Id == note.Id && source.Body == note.Body) found = true;
                if (OwnedSpillPointer.Is(queue))
                {
                    if (file is not null) return OwnedSpillPointer.FileContent.Different;
                    file = member;
                }
                var frozen = TaskCompletionNotification.TryReadDelivery(source.CompletionDeliveryJson);
                texts.Add(frozen?.LogicalNote ?? source.Body);
            }
            if (!found || file is null) return OwnedSpillPointer.FileContent.Different;
            owner = file.Row;
            digest = file.Note!.ContentDigest;
            body = ChannelPromptFormat.FormatBatch(texts.Take(texts.Count - 1).ToList(), texts[^1]);
        }
        var folder = owner.RemoteSpillBody is null ? await store.SessionFolderByIdAsync(owner.AgentSessionId, ct) : null;
        return await OwnedSpillPointer.FindContentAsync(owner, body, digest, folder, ct);
    }

    /// <summary>
    /// A land note is terminal once its request is no longer pending; a note without a request
    /// (completion, delivery failure, dispatch base) once its task is Succeeded, Failed or Canceled.
    /// A missing request or task, a provider wait and a legacy Check note never are.
    /// </summary>
    private async Task<bool> IsTerminalAsync(AgentTaskLandNotification note, CancellationToken ct)
    {
        if (note.Kind is LandNotificationKind.ProviderInputWait or LandNotificationKind.LegacyCheckNote) return false;
        if (note.RequestId is not null) return await RequestTerminalAsync(note, ct);
        var status = await store.TaskStatusAsync(note.TaskId, ct);
        return status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled;
    }

    private async Task<bool> RequestTerminalAsync(AgentTaskLandNotification note, CancellationToken ct) =>
        note.RequestId is Guid requestId
        && await store.RequestPendingAsync(requestId, ct) == false;

    private async Task SettleHeldSupersededAsync(AgentTaskLandNotification note, DateTime now, CancellationToken ct)
    {
        note.State = LandNotificationState.NotRequired;
        note.LastErrorCode = HeldSupersededCode;
        note.LastErrorAt = now;
        await uow.SaveAsync(ct);
        scanCache?.Invalidate(note.Id);
    }

    /// <summary>
    /// CARD-0544 G-112. When the frozen note names a report file, that file must hold the
    /// snapshot's raw result. A missing or different file is regenerated from the snapshot through
    /// the existing report store; a regenerated path that differs from the one the note names
    /// leaves delivery unresolved rather than pointing at other content.
    /// CARD-1605 bounds that one store attempt at five seconds. The preliminary usability read
    /// stays on the caller token. Allowance expiry becomes completion_report_unavailable so the
    /// existing retry row can be saved; caller shutdown still propagates.
    /// </summary>
    private async Task<string?> EnsureSnapshotReportAsync(TaskCompletionNotification.Snapshot snapshot, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(snapshot.ReportFilePath)
            || !snapshot.RawBody.Contains(snapshot.ReportFilePath, StringComparison.Ordinal))
            return null;
        // Settlement can name the delegate's own file. It need not repeat the result, and no store can recreate it.
        if (snapshot.ReportFilePath == Path.Combine(snapshot.WorkingDirectory, ".antiphon",
                $"task-{DelegationReportFormatter.Short(snapshot.TaskId)}.md"))
            return null;
        if (reports is null)
            return await FileHasSha256Async(snapshot.ReportFilePath, snapshot.RawSha256, ct) ? null : "completion_report_unavailable";
        if (await reports.IsUsableAsync(snapshot.ReportFilePath, snapshot.RawResult, ct))
            return null;
        using var allowance = CancellationTokenSource.CreateLinkedTokenSource(ct);
        allowance.CancelAfter(SnapshotReportStoreAllowance);
        try
        {
            var regenerated = await reports.StoreAsync(new AgentTask
            {
                Id = snapshot.TaskId,
                RootTaskId = snapshot.RootTaskId,
                Result = snapshot.RawResult,
                RepoPath = snapshot.RepoPath,
                WorkingDirectory = snapshot.WorkingDirectory,
                WorktreePath = snapshot.WorktreePath,
            }, allowance.Token);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (allowance.IsCancellationRequested) return "completion_report_unavailable";
            return regenerated.Path is { } path
                && string.Equals(Path.GetFullPath(path), Path.GetFullPath(snapshot.ReportFilePath), StringComparison.OrdinalIgnoreCase)
                ? null : "completion_report_unavailable";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "completion_report_unavailable";
        }
    }

    internal static async Task<bool> FileHasSha256Async(string path, string? sha256, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return false;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                .Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    // CARD-1121 W-10: a cache fault is a refusal, never a failed note; the caller keeps today's scan.
    private LandReceiptScanCache.Context? ReceiptScanContext(AgentTaskLandNotification note, SessionQueuedMessage row,
        SessionStatus destinationStatus, string expected)
    {
        if (scanCache is null) return null;
        try
        {
            if (LandReceiptScanCache.TryBuildContext(note, row, destinationStatus, expected, out var context, out var refusal))
                return context;
            scanCache.RecordRefusal(refusal);
        }
        catch (Exception) { }
        return null;
    }

    private LandReceiptScanCache.StateStamp? ReceiptStamp(LandReceiptScanCache.Observation observation, DateTime? destinationStartedAt)
    {
        try
        {
            if (LandReceiptScanCache.StateStamp.TryCreate(observation, destinationStartedAt, out var stamp, out var refusal))
                return stamp;
            scanCache?.RecordRefusal(refusal);
        }
        catch (Exception) { }
        return null;
    }

    internal static int RetrySeconds(int attempt) => (int)Math.Min(300, 5 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 10)));

    /// <summary>Total preparation-plus-I/O allowance for one snapshot regeneration store attempt.</summary>
    private static readonly TimeSpan SnapshotReportStoreAllowance = TimeSpan.FromSeconds(5);
}
