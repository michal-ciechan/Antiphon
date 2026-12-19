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
/// released only when its task is terminal, its runner session holds no seat, no settlement sync debt is
/// Pending or Held (CARD-2451: a Held <c>settlement_sync_episode_changed</c> debt does not count, see
/// <see cref="DebtHoldsSlot"/>), and no live task follows up on it. The path is cleared only after the runner's reply
/// (released, already free or quarantined); the slot id and generation stay on the task as history.
/// A refused or lost reply leaves the task owed for the next pass. Blocked tasks are never released.
/// A runner that does not know the slot (<c>slot_unknown</c>) is asked at most <see cref="UnknownSlotAttempts"/>
/// times per slot and generation; then the reconciler stops and records <see cref="WorkspaceSlotCodes.ReleaseStuck"/>
/// for an operator (D-3, review 3a354688), never a silent forever-retry and never a guessed release stamp.
/// The drain rebind shares the count, and the operator records the release through
/// <see cref="RecordOperatorReleaseAsync"/> (review f4c293bc D-1). The count and the stuck record are keyed by the
/// task attempt as well (CARD-1649 A-1): a reset runner can lease the same slot and generation to the same task again.
/// </summary>
public sealed class WorkspaceSlotReleaseService(
    IWorkspaceSlotReleaseStore store, IUnitOfWork unitOfWork, RemoteWorkspaceService remote, TimeProvider clock, ILogger<WorkspaceSlotReleaseService> logger)
{
    private static readonly AgentTaskStatus[] Terminal = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];
    internal const int UnknownSlotAttempts = 3;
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

    /// <summary>One pass. Returns how many slots the runners confirmed released.</summary>
    public async Task<int> ReconcileAsync(CancellationToken ct)
    {
        var owed = await store.ListOwedAsync(ct);
        var released = 0;
        foreach (var task in owed)
        {
            if (!await EligibleAsync(task, ct))
                continue;
            var unknown = await UnknownAttemptsAsync(store, task, ct);
            if (unknown >= UnknownSlotAttempts)
                continue;
            PhoneHomeWorkspaceSlotReleaseResponse response;
            try
            {
                response = await remote.ReleaseSlotAsync(task, ct, taskSettled: true);
            }
            catch (ConflictException ex) when (IsUnknownSlot(ex))
            {
                RecordUnknown(store, task, unknown, clock.GetUtcNow().UtcDateTime);
                await unitOfWork.SaveAsync(ct);
                logger.LogWarning("Workspace slot {Slot} generation {Generation} of task {Task} is unknown to runner {Runner} (attempt {Attempt})",
                    task.RemoteWorkspaceSlotId, task.RemoteWorkspaceSlotGeneration, task.Id, task.RunnerId, unknown + 1);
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
            task.RemoteWorktreePath = null;
            task.RemoteWorkspaceSlotReleasedAt = now;
            if (response.Outcome == "quarantined")
                store.AddEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = $"{WorkspaceSlotCodes.Quarantined}: runner '{task.RunnerId}' kept slot {task.RemoteWorkspaceSlotId}'s directory in quarantine (unpushed work, dirt or a lingering process) and re-homed the slot.",
                    At = now,
                });
            await unitOfWork.SaveAsync(ct);
            released++;
        }

        return released;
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

    /// <summary>CARD-1649 A-1. The slot, generation and task attempt a stuck release belongs to.</summary>
    private static string AttemptText(AgentTask task) => SlotText(task) + $" task attempt {task.Attempt}";

    private static string UnknownPrefix(AgentTask task) => WorkspaceSlotCodes.ReleaseUnknown + ": " + AttemptText(task) + " ";

    private static string StuckPrefix(AgentTask task) => WorkspaceSlotCodes.ReleaseStuck + ": " + AttemptText(task) + " ";

    /// <summary>A 409 whose runner detail is <see cref="WorkspaceSlotCodes.UnknownSlot"/>: the runner has no record of the slot.</summary>
    internal static bool IsUnknownSlot(Exception ex) =>
        ex is ConflictException && ex.Message.StartsWith(WorkspaceSlotCodes.UnknownSlot, StringComparison.Ordinal);

    /// <summary>
    /// How many times the task's runner has answered <see cref="WorkspaceSlotCodes.UnknownSlot"/> for this slot,
    /// generation and task attempt. The terminal reconciler and the drain rebind (review f4c293bc D-1) share the one count.
    /// </summary>
    internal static Task<int> UnknownAttemptsAsync(IWorkspaceSlotReleaseStore store, AgentTask task, CancellationToken ct) =>
        store.CountWarningsAsync(task.Id, UnknownPrefix(task), ct);

    /// <summary>
    /// Adds the attempt record after a <see cref="WorkspaceSlotCodes.UnknownSlot"/> answer and, on the last attempt,
    /// the <see cref="WorkspaceSlotCodes.ReleaseStuck"/> record. The caller saves. Returns true once the bound is reached.
    /// </summary>
    internal static bool RecordUnknown(IWorkspaceSlotReleaseStore store, AgentTask task, int prior, DateTime at)
    {
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = UnknownPrefix(task) + $"was refused as {WorkspaceSlotCodes.UnknownSlot} by runner '{task.RunnerId}' (attempt {prior + 1} of {UnknownSlotAttempts}).",
            At = at,
        });
        if (prior + 1 < UnknownSlotAttempts)
            return false;
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = StuckPrefix(task) + $"is unknown to runner '{task.RunnerId}' after {UnknownSlotAttempts} attempts; nothing asks it again. "
                + "Find the runner that holds the lease and release it there, or record the release with "
                + $"POST {RecordReleaseRoute(task.RunnerId!, task.RemoteWorkspaceSlotId!)}.",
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
    /// is bound to, only after the bounded <see cref="WorkspaceSlotCodes.UnknownSlot"/> attempts recorded the stuck
    /// state for the task's current attempt, and never while the task is Dispatched, Working or Blocked (CARD-1649 A-1:
    /// a reset runner may have leased the same slot and generation to a new attempt). Anything else is a refusal; nothing
    /// is sent to a runner and no directory is touched. The audit event names the requester (A-2). The stamp is one
    /// conditional update in the audit event's transaction (CARD-1656 A-1), so a task that changes after the checks keeps its lease.
    /// </summary>
    internal static async Task RecordOperatorReleaseAsync(
        IWorkspaceSlotReleaseStore store, IUnitOfWork unitOfWork, ISetBasedWriter writer, TimeProvider clock, string runnerId, string slotId, Guid taskId, int generation, string reason,
        string requester, CancellationToken ct)
    {
        var task = await store.FindTaskAsync(taskId, ct)
            ?? throw new NotFoundException("AgentTask", taskId);
        if (!string.Equals(task.RunnerId, runnerId, StringComparison.Ordinal)
            || !string.Equals(task.RemoteWorkspaceSlotId, slotId, StringComparison.Ordinal)
            || (task.RemoteWorkspaceSlotGeneration ?? 0) != generation)
            throw new ConflictException(
                $"Task {taskId} is not bound to workspace slot {slotId} generation {generation} on runner '{runnerId}'.",
                "workspace_slot_release_mismatch");
        if (task.RemoteWorkspaceSlotReleasedAt is not null)
            throw new ConflictException($"The release of {SlotText(task)} is already recorded.", "workspace_slot_release_recorded_already");
        if (HoldingLease.Contains(task.Status))
            throw new ConflictException(
                $"Task {taskId} is {task.Status} on runner '{runnerId}' and holds {SlotText(task)}; its release is never recorded.",
                TaskLiveCode);
        var stuck = StuckPrefix(task);
        if (!await store.HasWarningAsync(task.Id, stuck, ct))
        {
            var anyAttempt = WorkspaceSlotCodes.ReleaseStuck + ": " + SlotText(task) + " task attempt ";
            if (await store.HasWarningAsync(task.Id, anyAttempt, ct))
                throw new ConflictException(
                    $"{SlotText(task)} was {WorkspaceSlotCodes.ReleaseStuck} for another attempt of task {taskId}, not attempt {task.Attempt}; "
                    + "the current lease is not the stuck one.", AttemptMismatchCode);
            throw new ConflictException(
                $"{SlotText(task)} is not {WorkspaceSlotCodes.ReleaseStuck}; release it on its runner.", "workspace_slot_release_not_stuck");
        }
        // CARD-1656 A-1. The checks above read the task; the stamp lands only if the row still matches them, in one
        // conditional update with the audit event in the same transaction. A task that went Dispatched, Working or
        // Blocked (or changed attempt, binding or release) since is refused and keeps its lease.
        var now = clock.GetUtcNow().UtcDateTime;
        var attempt = task.Attempt;
        await using var transaction = await unitOfWork.BeginAsync(ct);
        var stamped = await writer.UpdateAsync<AgentTask>(
            t => t.Id == taskId && t.Attempt == attempt && t.RunnerId == runnerId && t.RemoteWorkspaceSlotId == slotId
                && (t.RemoteWorkspaceSlotGeneration ?? 0) == generation && t.RemoteWorkspaceSlotReleasedAt == null
                && !HoldingLease.Contains(t.Status),
            [ColumnValue<AgentTask>.Of(t => t.RemoteWorkspaceSlotReleasedAt, (DateTime?)now),
             ColumnValue<AgentTask>.Of(t => t.RemoteWorktreePath, (string?)null)], ct);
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
            Detail = $"{WorkspaceSlotCodes.ReleaseRecorded}: {AttemptText(task)} on runner '{runnerId}' recorded released by the operator '{requester}': {reason}",
            At = now,
        });
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// CARD-2451. Whether an open settlement sync debt keeps a terminal task's workspace slot leased. Pending does:
    /// its sync compares the task's <see cref="AgentTask.RemoteWorktreePath"/>, which a release clears. So does every
    /// Held reason but one. A debt Held <see cref="RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged"/> is never
    /// fast-forwarded and never re-observed (<see cref="SettlementSyncRecoveryService"/> only restamps it), so holding
    /// the slot for it kept finished tasks' slots leased for weeks and starved the pool. The runner's release still
    /// quarantines a slot with unpushed work or dirt, and the debt row and its attention warning are unchanged.
    /// </summary>
    internal static bool DebtHoldsSlot(AgentTaskSyncDebtState state, string reasonCode) =>
        state == AgentTaskSyncDebtState.Pending
        || (state == AgentTaskSyncDebtState.Held
            && !string.Equals(reasonCode, RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged, StringComparison.Ordinal));

    internal async Task<bool> EligibleAsync(AgentTask task, CancellationToken ct)
    {
        if (!Terminal.Contains(task.Status))
            return false;
        if (task.AgentSessionId is Guid sessionId
            && await store.SessionHoldsSeatAsync(sessionId, ct))
            return false;
        if ((await store.ListOpenDebtsAsync(task.Id, ct)).Any(debt => DebtHoldsSlot(debt.State, debt.ReasonCode)))
            return false;
        return !await store.HasFollowUpAsync(task.Id, Live, ct);
    }
}

/// <summary>CARD-0824 S1. Runs the release reconciler every minute while <c>Delegation:WorkspaceSlotsEnabled</c> is on.</summary>
public sealed class WorkspaceSlotReleaseHostedService(
    IServiceScopeFactory scopes, IOptions<DelegationSettings> settings, TimeProvider clock,
    ILogger<WorkspaceSlotReleaseHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (settings.Value.WorkspaceSlotsEnabled)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(stoppingToken);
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
