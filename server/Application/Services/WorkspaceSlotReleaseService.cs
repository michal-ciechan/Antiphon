using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0824 S1 D-B/D-10. The server owns the release decision for a runner workspace slot. A slot is
/// released only when its task is terminal, its runner session holds no seat and no live task follows up on it.
/// Only automatic reconciliation can release a separate, published Linux mirror while desktop sync is Pending.
/// The path is cleared only after the runner's reply
/// (released, already free or quarantined); the slot id and generation stay on the task as history.
/// A refused or lost reply leaves the task owed for the next pass. Blocked tasks are never released.
/// A runner that cannot confirm the slot or generation is asked at most <see cref="UnknownSlotAttempts"/>
/// times per slot and generation; then the reconciler stops and records <see cref="WorkspaceSlotCodes.ReleaseStuck"/>
/// for an operator (D-3, review 3a354688), never a silent forever-retry and never a guessed release stamp.
/// The drain rebind shares the count, and the operator records the release through
/// <see cref="RecordOperatorReleaseAsync"/> (review f4c293bc D-1). The count and the stuck record are keyed by the
/// task attempt as well (CARD-1649 A-1): a reset runner can lease the same slot and generation to the same task again.
/// </summary>
public sealed class WorkspaceSlotReleaseService(
    IWorkspaceSlotReleaseStore store, IUnitOfWork unitOfWork, RemoteWorkspaceService remote, TimeProvider clock,
    ILogger<WorkspaceSlotReleaseService> logger, IOptions<DelegationSettings>? settings = null)
{
    private readonly bool _releaseWhilePending = settings?.Value.ReleaseWorkspaceSlotsWhileSyncPending == true;
    private static readonly AgentTaskStatus[] Terminal = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];
    internal const int UnknownSlotAttempts = SlotReleaseHistory.RefusalLimit;
    /// <summary>CARD-1649 A-2. The longest requester the operator route records, in UTF-16 code units (<see cref="string.Length"/>).</summary>
    internal const int MaxRequesterLength = 64;
    internal const string AttemptMismatchCode = "workspace_slot_release_attempt_mismatch";
    internal const string TaskLiveCode = "workspace_slot_release_task_live";
    /// <summary>CARD-1656 A-1. The task changed between the checks and the conditional stamp.</summary>
    internal const string ChangedCode = "workspace_slot_release_changed";
    /// <summary>CARD-1649 A-1. A task in one of these states holds its lease; its release is never recorded.</summary>
    private static readonly AgentTaskStatus[] HoldingLease = [AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];
    private static readonly AgentTaskStatus[] Live =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    /// <summary>
    /// One pass. Returns how many slots the runners confirmed released. With <paramref name="directOnly"/> only direct
    /// slots (CARD-2140) are released, so turning <c>WorkspaceSlotsEnabled</c> off still stops named-runner traffic.
    /// </summary>
    public async Task<int> ReconcileAsync(CancellationToken ct, bool directOnly = false)
    {
        var owed = await store.ListOwedAsync(ct);
        var released = 0;
        foreach (var task in owed)
        {
            var direct = WindowsSlotCheckout.IsDirectSlot(task);
            if (directOnly && !direct)
                continue;
            // CARD-2140 S3b-1 (d): a direct slot whose release was already asked (claimed) and whose task was requeued since
            // has no session and is held by the dispatcher, so it is asked again and, once confirmed, re-armed below.
            var claimed = direct && !WindowsSlotCheckout.DirectSlotHeld(task);
            var custody = claimed && task.Status == AgentTaskStatus.Queued && task.AgentSessionId is null
                ? Custody.Clear : await CustodyAsync(task, ct);
            if (custody == Custody.Held)
                continue;
            var history = await store.ReadHistoryAsync(task, ct);
            if (history is null || history.Stuck || history.Refusals >= UnknownSlotAttempts)
                continue;
            // Legacy history can identify a sole candidate without a committed lease.
            // Pending release needs the exact preparation, with its store checked by ReleaseSlotAsync.
            if (custody == Custody.PublishedPending && (!history.HasLeaseEvent || history.RunnerStoreId is null
                || history.PreparationId is not Guid preparation || preparation == Guid.Empty))
                continue;
            PhoneHomeWorkspaceSlotReleaseResponse response;
            try
            {
                // CARD-2140 S3b-1 (d): an unclaimed direct slot is claimed after the canonical branch is moved and before
                // the release is sent; a task requeued since the read refuses the claim and keeps its slot.
                response = await remote.ReleaseSlotAsync(task, history.RunnerStoreId, ct, taskSettled: true,
                    claim: direct && !claimed ? token => store.ClaimDirectReleaseAsync(task, token) : null);
            }
            catch (ConflictException ex) when (UnconfirmedReason(ex) is { } reason)
            {
                RecordUnknown(store, task, history, clock.GetUtcNow().UtcDateTime, reason);
                await unitOfWork.SaveAsync(ct);
                logger.LogWarning("Workspace slot {Slot} generation {Generation} of task {Task} refused by runner {Runner} (attempt {Attempt}): {Reason}",
                    task.RemoteWorkspaceSlotId, task.RemoteWorkspaceSlotGeneration, task.Id, task.RunnerId, history.Refusals + 1, reason);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Workspace slot {Slot} generation {Generation} of task {Task} was not released: {Reason}",
                    task.RemoteWorkspaceSlotId, task.RemoteWorkspaceSlotGeneration, task.Id, ex.Message);
                continue;
            }

            LogDeferred(logger, task, response);
            if (response.Outcome is not ("released" or "already_free" or "quarantined"))
                continue;
            var now = clock.GetUtcNow().UtcDateTime;
            var kept = task.WorktreePath;
            // CARD-2140 S3a: retire a direct slot's path in this same update, before the runner can reuse the slot, so
            // land, progress and every other reader of WorktreePath can never resolve this task to the next tenant.
            // D-1: the stamp is conditional on the task still being finished on the attempt read above (as the operator
            // path is, CARD-1656 A-1). A Reply or retry that requeued it meanwhile keeps its record; for a direct slot the
            // claim made the dispatcher hold that attempt, and the task is re-armed instead (S3b-1 (d)).
            await using var transaction = await unitOfWork.BeginAsync(ct);
            var stamped = await store.StampReleasedAsync(task, now, direct ? WindowsSlotCheckout.Released(task.Id) : null, ct);
            // CARD-2140 S3b-1 (d): a direct slot task requeued after its release was claimed goes back to the pending
            // sentinel in one conditional update, and its new attempt leases a new slot from the pushed branch.
            var rearmed = !stamped && direct && await store.RearmReleasedAsync(task, WindowsSlotCheckout.Pending(task.Id), ct);
            if (!stamped && !rearmed)
            {
                logger.LogWarning("Workspace slot {Slot} generation {Generation} of task {Task} answered {Outcome} but the task changed "
                    + "(requeued or no longer finished on attempt {Attempt}); the release was not recorded",
                    task.RemoteWorkspaceSlotId, task.RemoteWorkspaceSlotGeneration, task.Id, response.Outcome, task.Attempt);
                continue;
            }
            if (response.Outcome == "quarantined")
                store.AddEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = $"{WorkspaceSlotCodes.Quarantined}: runner '{task.RunnerId ?? RunnerPlatformWire.DesktopId}' kept slot {task.RemoteWorkspaceSlotId}'s directory"
                        + (direct ? $" {kept}" : "") + " in quarantine (unpushed work, dirt or a lingering process) and re-homed the slot.",
                    At = now,
                });
            if (rearmed)
                store.AddEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = $"direct_slot_rearmed: desktop workspace slot {task.RemoteWorkspaceSlotId} generation "
                        + $"{task.RemoteWorkspaceSlotGeneration ?? 0} was {response.Outcome} after the task was requeued; "
                        + "the new attempt leases a new slot from the pushed branch.",
                    At = now,
                });
            await unitOfWork.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            released++;
        }

        return released;
    }

    // The operator and the authenticated callback both use this decision. Only the
    // automatic retry ceiling is bypassed. Pending always holds here.
    private async Task<TerminalSlotRelease> RequireTerminalAsync(string runnerId, string slotId, Guid taskId,
        int generation, Guid revision, CancellationToken ct)
    {
        var task = await store.FindTaskAsync(taskId, ct) ?? throw new NotFoundException("AgentTask", taskId);
        if (task.RunnerId != runnerId || task.RemoteWorkspaceSlotId != slotId
            || task.RemoteWorkspaceSlotGeneration != generation || task.RemoteWorkspaceSlotReleasedAt != null
            || string.IsNullOrWhiteSpace(task.RemoteWorktreePath) || string.IsNullOrWhiteSpace(task.WorktreeBranch))
            throw Changed();
        if (!await EligibleAsync(task, ct))
            throw new ConflictException("The task or its session, sync debt or follow-up still holds the lease.", TaskLiveCode);
        if (task.ConcurrencyToken != revision || task.Attempt < 1)
            throw Changed();
        var history = await store.ReadHistoryAsync(task, ct);
        if (history?.PreparationId is not Guid preparation || preparation == Guid.Empty
            || !Guid.TryParse(history.RunnerStoreId, out var recipient) || recipient == Guid.Empty)
            throw new ConflictException("The lease has no unique runner preparation.", AttemptMismatchCode);
        return new(runnerId, recipient, slotId, generation, taskId, task.Attempt, revision, preparation,
            task.WorktreeBranch, task.RemoteWorktreePath);
    }

    private static ConflictException Changed() =>
        new("The workspace lease changed. Read the task again.", ChangedCode);

    internal async Task<SlotReleaseAuthority> CheckTerminalAsync(SlotReleaseAuthorityCheck check, CancellationToken ct)
    {
        var lease = check.Lease;
        try
        {
            var actual = await RequireTerminalAsync(lease.RunnerId, lease.SlotId, lease.TaskId, lease.Generation, lease.Revision, ct);
            return actual == lease ? new(check.RequestId, true) : new(check.RequestId, false, ChangedCode);
        }
        catch (HttpException ex) when (ex.StatusCode is 404 or 409)
        {
            return new(check.RequestId, false, ex.Code ?? ChangedCode);
        }
    }

    internal async Task<string> ReleaseTerminalAsync(string runnerId, string slotId, TerminalSlotReleaseRequest request,
        string requester, ISetBasedWriter writer, Func<TerminalSlotRelease, CancellationToken, Task<string>> send, CancellationToken ct)
    {
        var taskId = request.TaskId;
        var generation = request.Generation;
        var revision = request.Revision;
        var target = $"revision {revision} task {taskId} runner '{runnerId}' slot {slotId} generation {generation} ";
        var completed = "workspace_slot_terminal_completed " + target + "outcome ";
        // A completed task no longer joins the owed history. Only this exact
        // audited revision can replay. A record-release stamp alone cannot.
        foreach (var prior in new[] { "released", "quarantined" })
            if (await store.HasWarningAsync(taskId, completed + prior + " ", ct))
                return prior;

        var lease = await RequireTerminalAsync(runnerId, slotId, taskId, generation, revision, ct);
        var audit = $"preparation {lease.PreparationId} store {lease.RunnerStoreId} attempt {lease.Attempt} by {requester}: {request.Reason}";
        AddWarning("workspace_slot_terminal_requested " + target + audit, clock.GetUtcNow().UtcDateTime);
        await unitOfWork.SaveAsync(ct);

        string outcome;
        try
        {
            outcome = await send(lease, ct);
        }
        catch (HttpException ex)
        {
            logger.LogWarning("Terminal workspace release task {Task} slot {Slot} generation {Generation} refused {Code}",
                taskId, slotId, generation, ex.Code);
            throw;
        }
        logger.LogWarning("Terminal workspace release task {Task} slot {Slot} generation {Generation} runner {Runner} outcome {Outcome}",
            taskId, slotId, generation, runnerId, outcome);
        var now = clock.GetUtcNow().UtcDateTime;
        await using var transaction = await unitOfWork.BeginAsync(ct);
        var stamped = await writer.UpdateAsync<AgentTask>(
            t => t.Id == taskId && t.Attempt == lease.Attempt && t.ConcurrencyToken == revision
                && t.RunnerId == runnerId && t.RemoteWorkspaceSlotId == slotId && t.RemoteWorkspaceSlotGeneration == generation
                && t.RemoteWorktreePath == lease.Path && t.WorktreeBranch == lease.Branch
                && Terminal.Contains(t.Status) && t.RemoteWorkspaceSlotReleasedAt == null,
            [ColumnValue<AgentTask>.Of(t => t.RemoteWorkspaceSlotReleasedAt, (DateTime?)now),
             ColumnValue<AgentTask>.Of(t => t.RemoteWorktreePath, (string?)null)], ct);
        if (stamped != 1)
            throw Changed();
        AddWarning(completed + outcome + " " + audit, now);
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return outcome;

        void AddWarning(string detail, DateTime at) => store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Warning, Detail = detail, At = at,
        });
    }

    internal static void LogDeferred(ILogger logger, AgentTask task, PhoneHomeWorkspaceSlotReleaseResponse response)
    {
        if (response.Outcome != "deferred")
            return;

        var reason = response.Detail == "release in progress" ? "release in progress"
            : int.TryParse(response.Detail, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt)
                ? $"linger attempt {attempt}" : "unknown";
        logger.LogInformation(
            "Workspace slot release deferred on runner {Runner} slot {Slot} generation {Generation} task {Task} ageSeconds={AgeSeconds} reason={Reason}",
            task.RunnerId, task.RemoteWorkspaceSlotId, task.RemoteWorkspaceSlotGeneration, task.Id,
            (object?)response.AgeSeconds ?? "unknown", reason);
    }

    private static string SlotText(AgentTask task) =>
        $"slot {task.RemoteWorkspaceSlotId} generation {task.RemoteWorkspaceSlotGeneration ?? 0}";

    /// <summary>
    /// The refusals that count toward <see cref="UnknownSlotAttempts"/>. Review 84f428f4 D-1: so does a direct slot whose
    /// canonical branch cannot reach the pushed tip by itself (it no longer descends to the origin branch, or that branch is
    /// gone), because it would otherwise retry for ever in silence. A busy lease or an unreachable origin is transient and
    /// is not counted.
    /// </summary>
    internal static string? UnconfirmedReason(ConflictException ex) =>
        ex.Message.StartsWith(WorkspaceSlotCodes.UnknownSlot, StringComparison.Ordinal) ? WorkspaceSlotCodes.UnknownSlot
        : ex.Message.StartsWith(WorkspaceSlotCodes.GenerationMismatch, StringComparison.Ordinal) ? WorkspaceSlotCodes.GenerationMismatch
        : ex.Code == RemoteWorkspaceService.BranchNotAdvancedCode && ex.Extensions?.GetValueOrDefault("reason") is string reason
            && reason is RemoteSettlementSyncReasons.Diverged or RemoteSettlementSyncReasons.BranchNotPushed
            ? $"{RemoteWorkspaceService.BranchNotAdvancedCode} ({reason})"
        : null;

    /// <summary>
    /// Adds the attempt record after a slot or generation refusal and, on the last attempt,
    /// the <see cref="WorkspaceSlotCodes.ReleaseStuck"/> record. The caller saves. Returns true once the bound is reached.
    /// </summary>
    internal static bool RecordUnknown(IWorkspaceSlotReleaseStore store, AgentTask task, SlotReleaseHistory history, DateTime at, string reason)
    {
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"{WorkspaceSlotCodes.ReleaseUnknown}: {history.Key}was refused as {reason} (attempt {history.Refusals + 1} of {UnknownSlotAttempts}).",
            At = at,
        });
        if (history.Refusals + 1 < UnknownSlotAttempts)
            return false;
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"{WorkspaceSlotCodes.ReleaseStuck}: {history.Key}was refused after {UnknownSlotAttempts} attempts ({reason}). Automatic retries stopped. "
                + (reason.StartsWith(RemoteWorkspaceService.BranchNotAdvancedCode, StringComparison.Ordinal)
                    ? $"The canonical branch {task.WorktreeBranch} was not moved to its pushed tip and stays where it is. " : "")
                + "Find the runner that holds the lease and release it there, or record the release with "
                + $"POST {RecordReleaseRoute(task.RunnerId ?? RunnerPlatformWire.DesktopId, task.RemoteWorkspaceSlotId!)}.",
            At = at,
        });
        return true;
    }

    internal static string RecordReleaseRoute(string runnerId, string slotId) =>
        $"/api/session-runners/{runnerId}/workspace-slots/{slotId}/record-release";

    /// <summary>
    /// CARD-1649 A-2. The requester the operator route records: at most <see cref="MaxRequesterLength"/> UTF-16 code units
    /// (CARD-1670 (c): a character outside the Basic Multilingual Plane counts as two),
    /// none of them a control, format, line separator or paragraph separator character (CARD-1656 A-3: the label is
    /// written into the audit event and the log line), and never holding the presented operator token in any letter
    /// case (A-4: the token is hex, so an upper-case copy is the same credential).
    /// </summary>
    internal static bool IsAcceptableRequester(string requester, string presentedToken) =>
        requester.Length <= MaxRequesterLength
        && !requester.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
            or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        && (presentedToken.Length == 0 || !requester.Contains(presentedToken, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Review f4c293bc D-1. The operator's way out of <see cref="WorkspaceSlotCodes.ReleaseStuck"/>: stamps
    /// <see cref="AgentTask.RemoteWorkspaceSlotReleasedAt"/> for the task's current slot and generation on the runner it
    /// is bound to, only after the bounded slot or generation refusals recorded the stuck
    /// state for the task's current attempt, and never while the task is Dispatched, Working or Blocked (CARD-1649 A-1:
    /// a reset runner may have leased the same slot and generation to a new attempt). Anything else is a refusal; nothing
    /// is sent to a named runner and no directory is touched (a direct slot: see the return value). The audit event names the requester (A-2). The stamp is one
    /// conditional update in the audit event's transaction (CARD-1656 A-1), so a task that changes after the checks keeps its lease.
    /// </summary>
    /// <returns>Null for a named runner (nothing is sent). For a direct slot, Review 90496e19 N-2: what the desktop runner
    /// answered when asked to free the lease (<see cref="DirectWorkspaceSlotOperations.FreeRecordedLeaseAsync"/>); a record
    /// already stamped asks it again instead of refusing.</returns>
    internal static async Task<string?> RecordOperatorReleaseAsync(
        IWorkspaceSlotReleaseStore store, IUnitOfWork unitOfWork, ISetBasedWriter writer, TimeProvider clock, string runnerId, string slotId, Guid taskId, int generation, string reason,
        string requester, CancellationToken ct, IDirectWorkspaceSlotClient? directSlots = null)
    {
        var task = await store.FindTaskAsync(taskId, ct)
            ?? throw new NotFoundException("AgentTask", taskId);
        // CARD-2140 S3b-1 (e): a direct slot (null runner) is recorded on runner "desktop", and only once its task is finished,
        // because recording it also retires the task's path to the released sentinel.
        var direct = WindowsSlotCheckout.IsDirectSlot(task);
        var bound = task.RunnerId;
        if (!string.Equals(direct ? RunnerPlatformWire.DesktopId : task.RunnerId, runnerId, StringComparison.Ordinal)
            || !string.Equals(task.RemoteWorkspaceSlotId, slotId, StringComparison.Ordinal)
            || (task.RemoteWorkspaceSlotGeneration ?? 0) != generation)
            throw new ConflictException(
                $"Task {taskId} is not bound to workspace slot {slotId} generation {generation} on runner '{runnerId}'.",
                "workspace_slot_release_mismatch");
        if (task.RemoteWorkspaceSlotReleasedAt is not null && direct && Terminal.Contains(task.Status))
            return await DirectWorkspaceSlotOperations.FreeRecordedLeaseAsync(directSlots, taskId, slotId, generation, ct);
        if (task.RemoteWorkspaceSlotReleasedAt is not null)
            throw new ConflictException($"The release of {SlotText(task)} is already recorded.", "workspace_slot_release_recorded_already");
        if (HoldingLease.Contains(task.Status))
            throw new ConflictException(
                $"Task {taskId} is {task.Status} on runner '{runnerId}' and holds {SlotText(task)}; its release is never recorded.",
                TaskLiveCode);
        if (direct && !Terminal.Contains(task.Status))
            throw new ConflictException(
                $"Task {taskId} is {task.Status} and holds desktop {SlotText(task)}; cancel it before recording the release.", TaskLiveCode);
        var history = await store.ReadHistoryAsync(task, ct);
        if (history is null || !history.Stuck)
        {
            var anyAttempt = WorkspaceSlotCodes.ReleaseStuck + ": " + SlotText(task) + " task attempt ";
            if (await store.HasWarningAsync(task.Id, anyAttempt, ct))
                throw new ConflictException(
                    $"{SlotText(task)} was {WorkspaceSlotCodes.ReleaseStuck} for another attempt or recipient of task {taskId}. "
                    + "The current lease has no matching stuck record.", AttemptMismatchCode);
            throw new ConflictException(
                $"{SlotText(task)} is not {WorkspaceSlotCodes.ReleaseStuck}; release it on its runner.", "workspace_slot_release_not_stuck");
        }
        // CARD-1656 A-1. The checks above read the task; the stamp lands only if the row still matches them, in one
        // conditional update with the audit event in the same transaction. A task that went Dispatched, Working or
        // Blocked (or changed attempt, binding or release) since is refused and keeps its lease.
        var now = clock.GetUtcNow().UtcDateTime;
        var attempt = task.Attempt;
        var revision = task.ConcurrencyToken;
        await using var transaction = await unitOfWork.BeginAsync(ct);
        ColumnValue<AgentTask>[] columns = direct
            ? [ColumnValue<AgentTask>.Of(t => t.RemoteWorkspaceSlotReleasedAt, (DateTime?)now),
               ColumnValue<AgentTask>.Of(t => t.RemoteWorktreePath, (string?)null),
               ColumnValue<AgentTask>.Of(t => t.WorktreePath, (string?)WindowsSlotCheckout.Released(taskId))]
            : [ColumnValue<AgentTask>.Of(t => t.RemoteWorkspaceSlotReleasedAt, (DateTime?)now),
               ColumnValue<AgentTask>.Of(t => t.RemoteWorktreePath, (string?)null)];
        var stamped = await writer.UpdateAsync<AgentTask>(
            t => t.Id == taskId && t.Attempt == attempt && t.RunnerId == bound && t.RemoteWorkspaceSlotId == slotId
                && t.ConcurrencyToken == revision
                && (t.RemoteWorkspaceSlotGeneration ?? 0) == generation && t.RemoteWorkspaceSlotReleasedAt == null
                && !HoldingLease.Contains(t.Status) && (!direct || Terminal.Contains(t.Status)),
            columns, ct);
        if (stamped != 1)
        {
            // CARD-1670 (b). A task deleted since the checks has no row to re-read: the same changed refusal, not a 500.
            var current = await store.ReadStatusAsync(taskId, ct);
            throw current is AgentTaskStatus status && HoldingLease.Contains(status)
                ? new ConflictException(
                    $"Task {taskId} became {status} on runner '{runnerId}' while its release was recorded and holds {SlotText(task)}; "
                    + "its release is never recorded.", TaskLiveCode)
                : new ConflictException(
                    $"Task {taskId} changed or was deleted while the release of {SlotText(task)} was recorded; read it again.", ChangedCode);
        }
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"{WorkspaceSlotCodes.ReleaseRecorded}: {history.Key}recorded released by the operator '{requester}': {reason}",
            At = now,
        });
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return direct ? await DirectWorkspaceSlotOperations.FreeRecordedLeaseAsync(directSlots, taskId, slotId, generation, ct) : null;
    }

    private enum Custody { Held, Clear, PublishedPending }

    internal async Task<bool> EligibleAsync(AgentTask task, CancellationToken ct) =>
        await CustodyAsync(task, ct) == Custody.Clear;

    private async Task<Custody> CustodyAsync(AgentTask task, CancellationToken ct)
    {
        if (!Terminal.Contains(task.Status))
            return Custody.Held;
        if (task.AgentSessionId is Guid sessionId
            && await store.SessionHoldsSeatAsync(sessionId, ct))
            return Custody.Held;
        var custody = Custody.Clear;
        foreach (var debt in await store.ListOpenDebtsAsync(task.Id, ct))
        {
            // CARD-2451. Held recovery never reads the runner slot.
            if (debt.State != AgentTaskSyncDebtState.Pending) continue;
            if (!_releaseWhilePending || !SettlementSyncWorkspaceSnapshot.CanRelease(task, debt)) return Custody.Held;
            custody = Custody.PublishedPending;
        }
        return await store.HasFollowUpAsync(task.Id, Live, ct) ? Custody.Held : custody;
    }
}

/// <summary>
/// CARD-0824 S1. Runs the release reconciler every minute while <c>Delegation:WorkspaceSlotsEnabled</c> is on.
/// CARD-2140 S3a: with a direct slot client registered it also runs with that flag off, releasing direct slots only, so
/// clearing <c>DesktopWorkspaceSlotsEnabled</c> stops admissions and still releases what was admitted.
/// </summary>
public sealed class WorkspaceSlotReleaseHostedService(
    IServiceScopeFactory scopes, IOptions<DelegationSettings> settings, TimeProvider clock,
    ILogger<WorkspaceSlotReleaseHostedService> logger, IServiceProviderIsService? registry = null) : BackgroundService
{
    private readonly bool _direct = registry?.IsService(typeof(IDirectWorkspaceSlotClient)) == true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (settings.Value.WorkspaceSlotsEnabled || _direct)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>()
                        .ReconcileAsync(stoppingToken, directOnly: !settings.Value.WorkspaceSlotsEnabled);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Workspace slot release pass failed");
                }
            }

            try { await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
