using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1082 D-5. Retries an accepted desktop fast-forward. At most 32 due rows. Pending Git
/// runs outside the claim transaction, and the only write is the debt row. An exhausted Held
/// recheck reads desktop HEAD inside its claim and does not fast-forward. An empty table costs the one
/// indexed read in <see cref="SweepAsync"/>. A Held row is re-checked every
/// <see cref="HeldRecheckMinutes"/> by restamping <c>NextAttemptAt</c>. Publication on master
/// can supersede a restamped Held row after ordinary recovery, without changing the checkout.
/// The Held claim does not infer retirement from registration because
/// <see cref="AgentTaskSyncDebt"/> has no registration id a complete retirement can be bound to.
/// A debt held for exhausted attempts is re-checked on that same hour by reading the desktop
/// worktree HEAD only. When that HEAD is the recorded source and the episode still matches, the
/// row becomes Ready and its attention warning clears. The recheck does not fetch, merge, or
/// fast-forward. Any other failure keeps the row Held and still moves the next attempt forward.
/// Pending recovery is unchanged.
/// This service does not read
/// <c>RunnerSyncDebtOnSettlement</c>: that switch stops settlement from minting a row, and a
/// row already accepted keeps recovering. CARD-1446 D-2: a Pending row admitted to sync
/// <see cref="DelegationSettings.RunnerSyncDebtMaxAttempts"/> times is Held
/// <c>settlement_sync_attempts_exhausted</c> at its next due claim, before Git.
/// </summary>
public sealed class SettlementSyncRecoveryService(ISettlementSyncRecoveryStore store, IUnitOfWork work,
    IRowLocks locks, TaskWorkspaceContextResolver workspaceContexts, RemoteWorkspaceService workspace,
    IEventBus events, TimeProvider clock, ILogger<SettlementSyncRecoveryService> logger,
    IOptions<DelegationSettings> delegation, ISettlementSyncPublicationReader? publicationReader = null)
{
    /// <summary>CARD-1136 D-3. Not a setting. A Held row is revisited at most once per hour.</summary>
    private const int HeldRecheckMinutes = 60;
    private const int PublicationLimit = 3;

    internal Func<string, CancellationToken, Task>? BoundaryAsync { get; set; }

    public async Task<AbandonSyncDebtReceipt> AbandonAsync(Guid taskId, Guid debtId, int expectedAttempt,
        string expectedSourceSha, string reason, IAgentTaskStore tasks, CancellationToken ct)
    {
        static ConflictException Changed() => new("The task or sync debt has changed.", "sync_debt_changed");

        var auditId = Guid.NewGuid();
        const string disposition = nameof(AgentTaskSyncDebtState.Abandoned);
        AgentTask task;
        await using (var tx = await work.BeginAsync(ct, joinExisting: false))
        {
            if (!await LockTaskAsync(taskId, ct)) throw new NotFoundException(nameof(AgentTask), taskId);
            task = await store.FindTaskAsync(taskId, ct) ?? throw new NotFoundException(nameof(AgentTask), taskId);
            var debt = await store.FindDebtAsync(debtId, ct);
            if (debt is null || debt.TaskId != taskId)
                throw new NotFoundException(nameof(AgentTaskSyncDebt), debtId);

            // An earlier attempt still owns its own obligation, even after slot release.
            if (task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)
                || debt.State != AgentTaskSyncDebtState.Held || debt.ConfirmedSha != null || debt.SourceReadyAt != null
                || debt.Attempt != expectedAttempt || debt.Attempt > task.Attempt || debt.SourceSha != expectedSourceSha)
                throw Changed();

            var now = clock.GetUtcNow().UtcDateTime;
            if (await store.MarkTerminalAsync(debt, AgentTaskSyncDebtState.Abandoned,
                RemoteSettlementSyncReasons.SettlementSyncAbandoned, null, now, ct) != 1)
                throw Changed();

            tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = auditId, AgentTaskId = taskId, Type = AgentTaskEventType.Warning, At = now,
                Detail = JsonSerializer.Serialize(new
                {
                    actor = "operator", at = now, taskId, debtId, settlementEventId = debt.SettlementEventId,
                    attempt = debt.Attempt, sourceSha = debt.SourceSha, previousReasonCode = debt.ReasonCode,
                    disposition, reason,
                }),
            });
            await work.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }

        try
        {
            await events.PublishToGroupAsync("dashboard", "AgentTaskChanged", new { taskId, rootId = task.RootTaskId }, ct);
        }
        catch (Exception ex)
        {
            // The committed warning is available on the next task read.
            logger.LogWarning("Settlement sync debt {DebtId} abandonment publish missed ({Type})", debtId, ex.GetType().Name);
        }
        return new(debtId, disposition, auditId);
    }

    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (work.InTransaction || System.Transactions.Transaction.Current is not null
            || store.HasPendingChanges) return 0;
        var now = clock.GetUtcNow().UtcDateTime;
        var due = await store.ListDueAsync(now, ct);
        var held = new List<DueSettlementSyncDebt>();
        var attempted = 0;
        foreach (var row in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var claim = await ClaimAsync(row, held, now, ct);
                if (claim is null) continue;
                attempted++;
                if (BoundaryAsync is not null) await BoundaryAsync("claimed", ct);
                var result = await workspace.SyncSettledAsync(claim.Task, claim.Debt, ct,
                    token => BeginAttemptAsync(claim, token));
                if (BoundaryAsync is not null) await BoundaryAsync("synced", ct);
                if (!await SaveAsync(claim, result, ct)) continue;
                if (BoundaryAsync is not null) await BoundaryAsync("saved", ct);
                // A missed publish is recoverable from the debt row on the next read.
                await events.PublishToGroupAsync("dashboard", "AgentTaskChanged",
                    new { taskId = claim.Task.Id, rootId = claim.Task.RootTaskId }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The claim already paced this row. A poison row must not starve its neighbor,
                // and the log must not keep a path or Git stderr.
                logger.LogWarning("Settlement sync debt {DebtId} sweep failed ({Type})", row.Debt.Id, ex.GetType().Name);
            }
        }
        await CheckPublicationAsync(held, now, ct);
        return attempted;
    }

    private async Task CheckPublicationAsync(List<DueSettlementSyncDebt> held, DateTime now, CancellationToken ct)
    {
        if (publicationReader is null || held.Count == 0) return;
        // Identical hourly deadlines otherwise put the same few folders first every time.
        if (held.Count > PublicationLimit)
        {
            var start = (int)(now.Ticks / TimeSpan.TicksPerHour * PublicationLimit % held.Count);
            held = held.Skip(start).Concat(held).Take(PublicationLimit).ToList();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8), clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        HashSet<Guid> published;
        try
        {
            published = await publicationReader.FindPublishedAsync(held, clock, budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Every candidate already has its next hourly check.
            return;
        }
        foreach (var row in held)
        {
            ct.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) return;
            var debt = row.Debt;
            if (!published.Contains(debt.Id)) continue;
            try
            {
                if (await store.MarkTerminalAsync(debt, AgentTaskSyncDebtState.Superseded,
                        "settlement_sync_published_on_master", null, now, budget.Token) == 1
                    && await store.FindTaskAsync(debt.TaskId, budget.Token) is { } task)
                    await events.PublishToGroupAsync("dashboard", "AgentTaskChanged",
                        new { taskId = task.Id, rootId = task.RootTaskId }, budget.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Settlement sync debt {DebtId} publication failed ({Type})", debt.Id, ex.GetType().Name);
            }
        }
    }

    private async Task<Claim?> ClaimAsync(DueSettlementSyncDebt row, List<DueSettlementSyncDebt> heldRows,
        DateTime due, CancellationToken ct)
    {
        var id = row.Debt.Id;
        (Guid TaskId, long Revision)? rescue = null;
        AgentTask? readyTask = null;
        await using (var tx = await work.BeginAsync(ct, joinExisting: false))
        {
            var snapshot = await store.FindDebtAsync(id, ct);
            if (snapshot is null) return null;
            await LockTaskAsync(snapshot.TaskId, ct);
            var debt = await store.GetDebtAsync(id, ct);
            if (debt.State == AgentTaskSyncDebtState.Held)
            {
                if (debt.NextAttemptAt is not null && debt.NextAttemptAt > due) return null;
                try
                {
                    // Only an exhausted row is observed. Every other Held reason stays a restamp.
                    if (debt.ReasonCode == RemoteSettlementSyncReasons.SettlementSyncAttemptsExhausted)
                    {
                        var matched = await ExhaustedDesktopMatchesAsync(debt, ct);
                        if (matched is not null && debt.SourceSha is string sourceSha
                            && await store.MarkExhaustedReadyAsync(id, debt.Revision, sourceSha, due, ct) == 1)
                        {
                            await tx.CommitAsync(ct);
                            readyTask = matched;
                        }
                    }

                    if (readyTask is null && await store.RescheduleHeldAsync(id, debt.Revision, due.AddMinutes(HeldRecheckMinutes), due, ct) == 1)
                    {
                        await tx.CommitAsync(ct);
                        // Only this claim's successful restamp can advance the original evidence fence.
                        if (row.Debt.Revision == debt.Revision)
                        {
                            row.Debt.Revision++;
                            heldRows.Add(row);
                        }
                    }
                    if (readyTask is null) return null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning("Settlement sync debt {DebtId} stays Held ({Type})", id, ex.GetType().Name);
                    try { await tx.RollbackAsync(ct); }
                    catch (Exception rollback) when (rollback is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        logger.LogWarning("Settlement sync debt {DebtId} stays Held ({Type})", id, rollback.GetType().Name);
                    }

                    rescue = (debt.TaskId, debt.Revision);
                }
            }
            else
            {
                if (debt.State != AgentTaskSyncDebtState.Pending || debt.NextAttemptAt is null || debt.NextAttemptAt > due)
                    return null;
                var task = await store.FindTaskAsync(debt.TaskId, ct);
                if (task?.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed)
                    || !await SettlementSyncWorkspaceSnapshot.MatchesAsync(workspaceContexts, task, debt, ct))
                {
                    await TerminalAsync(debt, AgentTaskSyncDebtState.Held,
                        RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged, due, ct);
                    await tx.CommitAsync(ct);
                    return null;
                }
                if (await RegistrationGoneAsync(task, debt, ct))
                {
                    await TerminalAsync(debt, AgentTaskSyncDebtState.Superseded,
                        RemoteSettlementSyncReasons.SettlementSyncSuperseded, due, ct);
                    await tx.CommitAsync(ct);
                    return null;
                }
                // CARD-1446 D-2: the cap is read before Git so an exhausted row costs one hourly restamp,
                // not a Git inspection every five minutes. 0 disables it.
                var cap = delegation.Value.RunnerSyncDebtMaxAttempts;
                if (cap > 0 && debt.Attempts >= cap)
                {
                    await TerminalAsync(debt, AgentTaskSyncDebtState.Held,
                        RemoteSettlementSyncReasons.SettlementSyncAttemptsExhausted, due, ct);
                    await tx.CommitAsync(ct);
                    logger.LogWarning("Settlement sync debt {DebtId} held after {Attempts} attempts", id, debt.Attempts);
                    return null;
                }
                // Claim the due row and pace recovery of an interrupted claim. Charge the
                // attempt separately, after workspace admission and before the first sync read.
                var next = due.AddMinutes(BackoffMinutes(debt.Attempts + 1));
                var changed = await store.PaceClaimAsync(debt, next, due, ct);
                if (changed != 1) return null;
                await tx.CommitAsync(ct);
                debt.Revision++;
                debt.NextAttemptAt = next;
                return new Claim(task, debt);
            }
        }

        if (readyTask is not null)
        {
            try
            {
                // A missed publish is recoverable from the debt row on the next read.
                await events.PublishToGroupAsync("dashboard", "AgentTaskChanged",
                    new { taskId = readyTask.Id, rootId = readyTask.RootTaskId }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Settlement sync debt {DebtId} ready publish missed ({Type})", id, ex.GetType().Name);
            }

            return null;
        }

        if (rescue is { } held)
            await RescheduleHeldInNewTransactionAsync(id, held.TaskId, held.Revision, due, ct);
        return null;
    }

    /// <summary>
    /// Exhausted debts only. The task episode must still match, and the desktop worktree HEAD
    /// must be the recorded source. Git failure or a mismatch returns null so the caller restamps.
    /// </summary>
    private async Task<AgentTask?> ExhaustedDesktopMatchesAsync(AgentTaskSyncDebt debt, CancellationToken ct)
    {
        var task = await store.FindTaskAsync(debt.TaskId, ct);
        if (!EpisodeMatches(task, debt)) return null;
        if (!await workspace.CheckoutHeadMatchesAsync(debt.WorktreePath, debt.SourceSha, ct)) return null;
        return task;
    }

    private async Task<bool> BeginAttemptAsync(Claim claim, CancellationToken ct)
    {
        // A replacement claim may have taken over while admission waited. Only the current
        // fence can spend an attempt and enter Git. Restamp pacing from the actual start.
        var now = clock.GetUtcNow().UtcDateTime;
        var next = now.AddMinutes(BackoffMinutes(claim.Debt.Attempts + 1));
        var changed = await store.BeginAttemptAsync(claim.Debt, next, now, ct);
        if (changed != 1) return false;
        claim.Debt.NextAttemptAt = next;
        return true;
    }

    private async Task<bool> SaveAsync(Claim claim, RemoteSettlementSyncResult result, CancellationToken ct)
    {
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        await LockTaskAsync(claim.Task.Id, ct);
        var task = await store.FindTaskAsync(claim.Task.Id, ct);
        // MatchesAsync below proves the original path and the fresh Published binding.
        // Only an actual release between these two observations can explain a lost path.
        var released = claim.Task.RemoteWorktreePath is not null && claim.Task.RemoteWorkspaceSlotReleasedAt is null
            && task is { RemoteWorktreePath: null, RemoteWorkspaceSlotReleasedAt: not null };
        var drifted = task is null
            || task.Status != claim.Task.Status
            || task.Attempt != claim.Task.Attempt
            || task.ProgressBaselineJson != claim.Task.ProgressBaselineJson
            || task.WorktreePath != claim.Task.WorktreePath
            || task.DesktopWorkspaceKind != claim.Task.DesktopWorkspaceKind
            || task.TaskRefWorkspaceBindingId != claim.Task.TaskRefWorkspaceBindingId
            // Checkout metadata can rotate the task token. RefOnly still binds its captured revision below.
            || task.WorktreeBranch != claim.Task.WorktreeBranch
            || task.WorkingDirectory != claim.Task.WorkingDirectory
            || task.Workspace != claim.Task.Workspace
            || task.Role != claim.Task.Role
            || task.SourceLandingOperationId != claim.Task.SourceLandingOperationId
            || task.RemoteWorkspaceSlotId != claim.Task.RemoteWorkspaceSlotId
            || task.RemoteWorkspaceSlotGeneration != claim.Task.RemoteWorkspaceSlotGeneration
            || task.RepoPath != claim.Task.RepoPath
            || task.RunnerId != claim.Task.RunnerId
            || task.ObservedPlatform != claim.Task.ObservedPlatform
            || task.RequiredPlatform != claim.Task.RequiredPlatform
            || !released && (task.RemoteWorktreePath != claim.Task.RemoteWorktreePath
                || task.RemoteWorkspaceSlotReleasedAt != claim.Task.RemoteWorkspaceSlotReleasedAt)
            || !await SettlementSyncWorkspaceSnapshot.MatchesAsync(workspaceContexts, task, claim.Debt, ct);
        var superseded = result.Reason == RemoteSettlementSyncReasons.RetirementReserved
            || (claim.Task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout
                && result.Reason == RemoteSettlementSyncReasons.IdentityMismatch && WorktreeMissing(claim.Debt))
            || await RegistrationGoneAsync(claim.Task, claim.Debt, ct);
        var ready = result.Confirmed
            && string.Equals(result.DesktopAfterSha, claim.Debt.SourceSha, StringComparison.Ordinal)
            && string.Equals(result.RemoteSha, claim.Debt.SourceSha, StringComparison.Ordinal)
            && string.Equals(result.FullRef, claim.Debt.FullRef, StringComparison.Ordinal);
        var held = result.State is RemoteSettlementSyncState.Refused or RemoteSettlementSyncState.NotApplicable
            || result.Reason == RemoteSettlementSyncReasons.BaselineUnavailable
            || result.Reason == RemoteSettlementSyncReasons.BranchNotPushed;
        AgentTaskSyncDebtState state;
        string reason;
        string? confirmed = null;
        DateTime? readyAt = null;
        DateTime? next = null;
        if (drifted)
        {
            state = AgentTaskSyncDebtState.Held;
            reason = RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged;
        }
        else if (superseded)
        {
            state = AgentTaskSyncDebtState.Superseded;
            reason = RemoteSettlementSyncReasons.SettlementSyncSuperseded;
        }
        else if (ready)
        {
            state = AgentTaskSyncDebtState.Ready;
            reason = RemoteSettlementSyncReasons.SettlementSyncReady;
            confirmed = claim.Debt.SourceSha;
            readyAt = clock.GetUtcNow().UtcDateTime;
        }
        // ResolveCurrentAsync also compares execution paths. A release during a RefOnly
        // inspection can invalidate that read. Keep the claim's deadline for a fresh read.
        else if (held && !(released && claim.Task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            && result.Reason == "ref_only_binding_state_changed"))
        {
            state = AgentTaskSyncDebtState.Held;
            reason = result.Reason ?? "runner_sync_unavailable";
        }
        else
        {
            state = AgentTaskSyncDebtState.Pending;
            reason = result.Reason ?? RemoteSettlementSyncReasons.LeaseBusy;
            next = claim.Debt.NextAttemptAt;
        }
        var now = clock.GetUtcNow().UtcDateTime;
        if (state == AgentTaskSyncDebtState.Held)
            next = now.AddMinutes(HeldRecheckMinutes);
        var changed = await store.SaveResultAsync(claim.Debt, state, reason, next, readyAt, confirmed, now, ct);
        await tx.CommitAsync(ct);
        return changed == 1;
    }

    private async Task TerminalAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime now, CancellationToken ct)
    {
        DateTime? next = state == AgentTaskSyncDebtState.Held ? now.AddMinutes(HeldRecheckMinutes) : null;
        await store.MarkTerminalAsync(debt, state, reason, next, now, ct);
    }

    private static bool EpisodeMatches(AgentTask? task, AgentTaskSyncDebt debt)
    {
        if (task is null) return false;
        if (task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed)) return false;
        if (task.Attempt != debt.Attempt) return false;
        if (!string.Equals(task.WorktreePath, debt.WorktreePath, StringComparison.Ordinal)) return false;
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary;
        return baseline is not null
            && string.Equals(baseline.LocalSha, debt.BaselineSha, StringComparison.Ordinal)
            && string.Equals(baseline.FullRef, debt.FullRef, StringComparison.Ordinal);
    }

    private async Task RescheduleHeldInNewTransactionAsync(
        Guid id, Guid taskId, long revision, DateTime due, CancellationToken ct)
    {
        try
        {
            work.Discard();
            await using var tx = await work.BeginAsync(ct, joinExisting: false);
            await LockTaskAsync(taskId, ct);
            var debt = await store.FindDebtAsync(id, ct);
            if (debt is null || debt.State != AgentTaskSyncDebtState.Held || debt.Revision != revision)
                return;
            if (await store.RescheduleHeldAsync(id, revision, due.AddMinutes(HeldRecheckMinutes), due, ct) == 1)
                await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Settlement sync debt {DebtId} stays Held ({Type})", id, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Pending fast-forward guard, checked before Git so a retired checkout is not fast-forwarded.
    /// The recorded worktree is missing, or any retirement row exists for this attempt.
    /// Held re-checks do not call this.
    /// </summary>
    private async Task<bool> RegistrationGoneAsync(AgentTask task, AgentTaskSyncDebt debt, CancellationToken ct)
    {
        // RefOnly owns a ref and no desktop registration. Neither absence nor foreign bytes
        // at its identity grants retirement authority. Snapshot/episode drift is Held above.
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly) return false;
        if (WorktreeMissing(debt)) return true;
        return await store.HasRetirementAsync(debt.TaskId, debt.Attempt, ct);
    }

    private static bool WorktreeMissing(AgentTaskSyncDebt debt) =>
        string.IsNullOrWhiteSpace(debt.WorktreePath) || !Directory.Exists(debt.WorktreePath);

    private static int BackoffMinutes(int attempts) => attempts switch { 1 => 1, 2 => 2, 3 => 4, _ => 5 };

    private Task<bool> LockTaskAsync(Guid taskId, CancellationToken ct) => locks.LockAsync<AgentTask>(taskId, ct);

    private sealed record Claim(AgentTask Task, AgentTaskSyncDebt Debt);
}
