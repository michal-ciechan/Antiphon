using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0412 sole granter and wait coordinator. Supervisor reconciliation issues at most one
/// outstanding grant per execution kind; queue/start/dispatch redeem it.
/// </summary>
public sealed partial class CapacityRecoveryService
{
    public const string CountedTaskLockKey = ICapacityRecoveryStore.CountedTaskLockKey;
    public const string CompatibilityCursorKey = ICapacityRecoveryStore.CompatibilityCursorKey;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;
    private readonly IOptions<SupervisionSettings> _supervisionOptions;
    private SupervisionSettings _supervision => _supervisionOptions.Value;
    private readonly ILogger<CapacityRecoveryService> _logger;
    private readonly LandDeliveryBoundary? _landBoundary;

    public CapacityRecoveryService(
        IServiceScopeFactory scopeFactory,
        TimeProvider time,
        IOptions<SupervisionSettings> settings,
        ILogger<CapacityRecoveryService> logger,
        LandDeliveryBoundary? landBoundary = null)
    {
        _scopeFactory = scopeFactory;
        _time = time;
        _supervisionOptions = settings;
        _logger = logger;
        _landBoundary = landBoundary;
    }

    public CapacityRecoverySettings Settings => _supervision.CapacityRecovery;

    public bool IsEnabled =>
        Settings.Enabled && _supervision.Enabled && _supervision.ApiErrorRecovery.Enabled;

    public int MaxAttempts =>
        Settings.EffectiveMaxEpisodeAttempts(_supervision.ApiErrorRecovery.WallDeathCap);

    public async Task ReconcileAsync(CancellationToken ct)
    {
        await ConsumePendingReleasesAsync(ct);
        if (!IsEnabled)
            return;
        await ReconcileCompatibilityAsync(ct);
        await CancelOrphanedWaitsAsync(ct);
        await ReconcileObsoleteConsumersAsync(ct);
        await RearmStalledAdmissionsAsync(ct);
        await GrantReadyAsync(ct);
    }

    public async Task<int> ConsumePendingReleasesAsync(CancellationToken ct)
    {
        var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
        var acknowledged = 0;
        while (true)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
            var pending = await store.ListPendingReleasesAsync(batch, ct);
            if (pending.Count == 0)
                break;

            var holdIds = pending.Select(h => h.Id).ToList();
            var links = await store.ListUnacknowledgedLinksAsync(holdIds, batch, ct);

            var now = UtcNow();
            foreach (var link in links)
            {
                link.ReleaseAcknowledgedAt = now;
                var wait = await store.FindWaitAsync(link.WaitId, ct);
                if (wait is null)
                    continue;
                wait.LatestClearObservedAt = now;
                var hold = pending.First(h => h.Id == link.HoldId);
                wait.ObservedClearCauses = MergeCause(wait.ObservedClearCauses, hold.ClearCause);
                wait.Version++;
                wait.UpdatedAt = now;
                if (wait.State == CapacityRecoveryWaitState.WaitingForHold)
                    wait.State = CapacityRecoveryWaitState.Ready;
            }

            foreach (var hold in pending)
            {
                var remaining = await store.CountUnacknowledgedLinksAsync(hold.Id, ct);
                if (remaining == 0)
                    hold.ReleaseConsumedAt = now;
            }

            await store.Work.SaveAsync(ct);
            acknowledged += links.Count;
            if (links.Count < batch && pending.All(h => h.ReleaseConsumedAt != null))
                break;
            if (links.Count == 0)
            {
                foreach (var hold in pending)
                    hold.ReleaseConsumedAt = now;
                await store.Work.SaveAsync(ct);
                break;
            }
        }

        return acknowledged;
    }

    public async Task<int> GrantReadyAsync(CancellationToken ct)
    {
        if (!IsEnabled)
            return 0;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var now = UtcNow();
        var granted = 0;

        foreach (var kind in Enum.GetValues<AgentKind>().Distinct())
        {
            ct.ThrowIfCancellationRequested();
            await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
            await store.TakeProviderLockAsync(kind, ct);
            var state = await store.FindProviderStateAsync(kind, ct);
            if (state is null)
            {
                state = new CapacityRecoveryProviderState { Kind = kind, UpdatedAt = now };
                store.AddProviderState(state);
            }

            var skipGrant = false;
            if (state.GrantedWaitId is { } outstanding)
            {
                var current = await store.FindWaitAsync(outstanding, ct);
                // A canceled or parked selection is not demand, and releasing or rotating it
                // here would skip the queue-gate lock. Hold that grant only for an unfinished
                // candidate whose grant has not expired. A finished wait, or any expired grant,
                // is cleared with no re-arm and no queue re-key.
                if (current is not null && await ObsoleteSelectionAttachedAsync(store, current, ct))
                {
                    if (!IsFinished(current)
                        && CapacityRecoveryPolicy.IsGrantCandidate(current)
                        && !GrantExpired(state, now))
                    {
                        skipGrant = true;
                    }
                    else
                    {
                        ClearGrant(state, now);
                    }
                }
                else if (current is not null && await DemandIsProvenAbsentAsync(store, current, now, ct))
                {
                    // Precedence over expiry: an empty action must not rotate through Deferred.
                    var lost = await ApplyDemandLossAsync(store, current, now, ct);
                    if (lost)
                    {
                        store.Detach(current);
                    }
                    if (lost
                        && state.GrantedWaitId == current.Id
                        && state.GrantedActionKey == current.ActionKey)
                    {
                        ClearGrant(state, now);
                    }
                    else if (GrantExpired(state, now))
                    {
                        ClearGrant(state, now);
                    }
                    else
                    {
                        skipGrant = true;
                    }
                }
                else if (current is null || !StillHoldsGrant(current, state, now))
                {
                    await RecordRevokedGrantAsync(store, current, state, now, ct);
                    state.GrantedWaitId = null;
                    state.GrantedActionKey = null;
                    state.GrantedAt = null;
                }
                else
                {
                    skipGrant = true;
                }
            }

            if (!skipGrant && !(state.NextAdmissionAt is { } due && due > now))
            {
                var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
                var candidates = await store.ListGrantCandidatesAsync(kind, now, DeliveryAttemptCap, batch, ct);

                CapacityRecoveryWait? winner = null;
                foreach (var wait in candidates)
                {
                    // The query can return the tracked wait just revoked above. Save runs
                    // after this query, so a batch of one can spend the tick on that row's
                    // pre-rearm order; the due-time check drops it until the next tick.
                    if (!CapacityRecoveryPolicy.IsGrantCandidate(wait))
                        continue;
                    if (wait.DueAt is { } waitDue && waitDue > now)
                        continue;
                    if (CapacityRecoveryPolicy.AttemptWouldExhaust(wait.AdmissionCount, MaxAttempts)
                        && !wait.NeedsRevalidationGrant)
                    {
                        wait.State = CapacityRecoveryWaitState.Exhausted;
                        wait.Outcome = nameof(CapacityRecoveryWaitState.Exhausted);
                        wait.OutcomeReason = "max-episode-attempts";
                        wait.UpdatedAt = now;
                        wait.Version++;
                        continue;
                    }

                    if (await ObsoleteSelectionAttachedAsync(store, wait, ct)
                        || await DemandIsProvenAbsentAsync(store, wait, now, ct))
                        continue;

                    winner = wait;
                    break;
                }

                if (winner is not null)
                {
                    state.GrantedWaitId = winner.Id;
                    state.GrantedActionKey = winner.ActionKey;
                    state.GrantedAt = now;
                    state.GrantVersion++;
                    state.ExpectedWaitVersion = winner.Version;
                    state.ExpectedWaveRevision = state.WaveRevision;
                    state.ExpectedOwnerId = winner.TaskId ?? winner.AgentId ?? winner.SessionId;
                    state.UpdatedAt = now;
                    if (winner.State == CapacityRecoveryWaitState.Ready)
                        winner.State = CapacityRecoveryWaitState.ActionPending;
                    winner.UpdatedAt = now;
                    winner.Version++;
                    granted++;
                    _logger.LogInformation(
                        "Capacity recovery grant {ActionKey} kind {Kind} wait {WaitId} blockedAt {BlockedAt:u}",
                        winner.ActionKey, kind, winner.Id, winner.BlockedAt);
                }
            }

            await store.Work.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }

        return granted;
    }

    /// <summary>
    /// Test and compatibility only. Production consumes go through <see cref="RedeemOnAsync"/>
    /// or <see cref="ConsumeAdmittedAsync"/>.
    /// </summary>
    public async Task<CapacityRedemption> RedeemAsync(
        Guid waitId,
        string actionKey,
        AgentKind kind,
        CapacityRedemptionPath path,
        CancellationToken ct,
        string? refusalReason = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        await store.TakeProviderLockAsync(kind, ct);
        var now = UtcNow();
        var state = await store.FindProviderStateAsync(kind, ct);
        var wait = await store.FindWaitAsync(waitId, ct);
        if (state is null || wait is null)
            return CapacityRedemption.Refused("missing-grant");

        CapacityRedemption result;
        if (!IsEnabled)
            result = await DeferRedemptionAsync(store, wait, state, "feature-disabled", now, ct);
        else if (state.GrantedWaitId != waitId || state.GrantedActionKey != actionKey)
            return CapacityRedemption.Refused("grant-mismatch");
        else if (state.NextAdmissionAt is { } due && due > now)
            result = await DeferRedemptionAsync(store, wait, state, "clock-not-due", now, ct);
        else if (!string.IsNullOrWhiteSpace(refusalReason))
            result = await DeferRedemptionAsync(store, wait, state, refusalReason, now, ct);
        else
        {
            var revalidation = wait.NeedsRevalidationGrant;
            if (!revalidation)
            {
                if (CapacityRecoveryPolicy.AttemptWouldExhaust(wait.AdmissionCount, MaxAttempts))
                {
                    wait.State = CapacityRecoveryWaitState.Exhausted;
                    wait.Outcome = nameof(CapacityRecoveryWaitState.Exhausted);
                    wait.OutcomeReason = "max-episode-attempts";
                    ClearGrant(state, now);
                    wait.UpdatedAt = now;
                    wait.Version++;
                    await store.Work.SaveAsync(ct);
                    await tx.CommitAsync(ct);
                    return CapacityRedemption.Refused("exhausted");
                }

                wait.AdmissionCount++;
            }

            wait.NeedsRevalidationGrant = false;
            wait.State = CapacityRecoveryWaitState.Admitted;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Admitted);
            wait.OutcomeReason = path.ToString();
            wait.UpdatedAt = now;
            wait.Version++;
            state.LastActionKey = actionKey;
            state.LastActionAt = now;
            state.NextAdmissionAt = now.AddSeconds(Math.Max(1, Settings.AdmissionIntervalSeconds));
            ClearGrant(state, now);
            await store.Work.SaveAsync(ct);
            result = CapacityRedemption.Accepted(wait.AdmissionCount, revalidation);
        }

        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>
    /// Redeem on the caller's transaction. <paramref name="consume"/> false is the pre-claim gate:
    /// a valid grant is left untouched and durable refusals are written for the caller to commit.
    /// <paramref name="consume"/> true spends the grant. <see cref="CapacityConsumeReceipt.Launch"/>
    /// writes the launch receipt and requires <paramref name="launchSessionId"/>.
    /// <see cref="CapacityConsumeReceipt.Admitted"/> writes the same row <see cref="RedeemAsync"/>
    /// writes and no launch receipt. A revalidation grant (<c>Admitted</c> and
    /// <c>NeedsRevalidationGrant</c>) is consumable and is not incremented. A consume refusal
    /// writes nothing. This never commits, and it never refuses an expired-but-unrevoked grant (D-12).
    /// </summary>
    public async Task<CapacityRedemption> RedeemOnAsync(
        ICapacityRecoveryStore store,
        Guid waitId,
        string actionKey,
        AgentKind kind,
        CapacityRedemptionPath path,
        CancellationToken ct,
        bool consume,
        Guid? launchSessionId = null,
        CapacityConsumeReceipt receipt = CapacityConsumeReceipt.Launch,
        Guid? stampSessionId = null,
        DateTime? stampSessionStartedAt = null,
        int? expectedGrantVersion = null)
    {
        if (!store.Work.InTransaction)
            throw new InvalidOperationException("Capacity redemption requires an ambient transaction.");
        if (consume)
        {
            RejectDirtyLaunchRows(store);
            if (receipt == CapacityConsumeReceipt.Launch && launchSessionId is not Guid)
                throw new InvalidOperationException("Capacity consume requires the launch session.");
        }

        await store.TakeProviderLockAsync(kind, ct);
        var now = UtcNow();
        var state = await store.FindProviderStateAsync(kind, ct);
        if (state is not null)
            await store.ReloadAsync(state, ct);
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is not null)
            await store.ReloadAsync(wait, ct);
        if (state is null || wait is null)
            return CapacityRedemption.Refused("missing-grant");
        if (wait.State != CapacityRecoveryWaitState.ActionPending
            && !(wait.State == CapacityRecoveryWaitState.Admitted && wait.NeedsRevalidationGrant))
            return CapacityRedemption.Refused("not-action-pending");
        if (state.GrantedWaitId != waitId || state.GrantedActionKey != actionKey
            || (expectedGrantVersion is int version && state.GrantVersion != version))
            return CapacityRedemption.Refused("grant-mismatch");
        if (!IsEnabled)
            return consume
                ? CapacityRedemption.Refused("feature-disabled")
                : await DeferRedemptionAsync(store, wait, state, "feature-disabled", now, ct);
        if (state.NextAdmissionAt is { } due && due > now)
            return consume
                ? CapacityRedemption.Refused("clock-not-due")
                : await DeferRedemptionAsync(store, wait, state, "clock-not-due", now, ct);

        var revalidation = wait.NeedsRevalidationGrant;
        if (!revalidation && CapacityRecoveryPolicy.AttemptWouldExhaust(wait.AdmissionCount, MaxAttempts))
        {
            if (consume)
                return CapacityRedemption.Refused("exhausted");
            wait.State = CapacityRecoveryWaitState.Exhausted;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Exhausted);
            wait.OutcomeReason = "max-episode-attempts";
            ClearGrant(state, now);
            wait.UpdatedAt = now;
            wait.Version++;
            await store.Work.SaveAsync(ct);
            return CapacityRedemption.Refused("exhausted");
        }

        if (!consume)
            return CapacityRedemption.Accepted(wait.AdmissionCount, revalidation) with { GrantVersion = state.GrantVersion };

        if (!revalidation)
            wait.AdmissionCount++;
        wait.NeedsRevalidationGrant = false;
        wait.UpdatedAt = now;
        wait.Version++;
        if (receipt == CapacityConsumeReceipt.Admitted)
        {
            wait.State = CapacityRecoveryWaitState.Admitted;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Admitted);
            wait.OutcomeReason = path.ToString();
            if (stampSessionId is { } stampedSession)
                wait.SessionId = stampedSession;
            if (stampSessionStartedAt is { } stampedStart)
                wait.SessionStartedAt = stampedStart;
            // The provider UPDATE is the last command before the caller's COMMIT.
            await store.Work.SaveAsync(ct);
            AdvanceProviderClock(state, actionKey, now);
            await store.Work.SaveAsync(ct);
            return CapacityRedemption.Accepted(wait.AdmissionCount, revalidation);
        }

        wait.SessionId = wait.LaunchSessionId = launchSessionId;
        wait.DispatchAttemptId = Guid.NewGuid();
        wait.State = CapacityRecoveryWaitState.StartAccepted;
        wait.Outcome = nameof(CapacityRecoveryWaitState.StartAccepted);
        wait.OutcomeReason = path.ToString();
        AdvanceProviderClock(state, actionKey, now);
        await store.Work.SaveAsync(ct);
        return CapacityRedemption.Accepted(wait.AdmissionCount, revalidation);
    }

    /// <summary>
    /// Own-scope admitted consume. Takes the provider lock, then writes the provider row.
    /// Commits when the redemption is accepted and rolls back on a refusal.
    /// </summary>
    public async Task<CapacityRedemption> ConsumeAdmittedAsync(
        Guid waitId,
        string actionKey,
        AgentKind kind,
        CapacityRedemptionPath path,
        CancellationToken ct,
        Guid? stampSessionId = null,
        DateTime? stampSessionStartedAt = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        var result = await RedeemOnAsync(
            store, waitId, actionKey, kind, path, ct,
            consume: true,
            receipt: CapacityConsumeReceipt.Admitted,
            stampSessionId: stampSessionId,
            stampSessionStartedAt: stampSessionStartedAt);
        if (result.Ok)
            await tx.CommitAsync(ct);
        else
            await tx.RollbackAsync(ct);
        return result;
    }

    /// <summary>
    /// Spend a failed supervisor start when the grant still matches. A refusal writes nothing.
    /// </summary>
    public Task<CapacityRedemption> ChargeFailedStartAsync(
        Guid waitId, string actionKey, AgentKind kind, CancellationToken ct) =>
        ConsumeAdmittedAsync(waitId, actionKey, kind, CapacityRedemptionPath.Start, ct);

    /// <summary>
    /// Cancel the agent's unfinished ActionPending or revalidation wait and clear its grant.
    /// AdmissionCount stays put. Own scope, provider lock then the provider row.
    /// </summary>
    public async Task ReleaseAgentReservationAsync(
        Guid agentId, AgentKind kind, string reason, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        await store.TakeProviderLockAsync(kind, ct);
        var now = UtcNow();
        var state = await store.FindProviderStateAsync(kind, ct);
        if (state is not null)
            await store.ReloadAsync(state, ct);
        var key = $"agent:{agentId:N}";
        var waits = await store.ListUnfinishedAgentWaitsAsync(agentId, key, kind, ct);
        foreach (var wait in waits)
        {
            await store.ReloadAsync(wait, ct);
            if (IsFinished(wait))
                continue;
            var revalidation = wait.State == CapacityRecoveryWaitState.Admitted && wait.NeedsRevalidationGrant;
            if (wait.State != CapacityRecoveryWaitState.ActionPending && !revalidation)
                continue;
            wait.State = CapacityRecoveryWaitState.Canceled;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Canceled);
            wait.OutcomeReason = reason;
            wait.Version++;
            wait.UpdatedAt = now;
            if (state?.GrantedWaitId == wait.Id)
                ClearGrant(state, now);
        }

        await store.Work.SaveAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Pre-claim gate. Own scope, so a durable refusal commits without the dispatcher's rows.</summary>
    public async Task<CapacityRedemption> RedeemGateAsync(
        Guid waitId, string actionKey, AgentKind kind, CapacityRedemptionPath path, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        var result = await RedeemOnAsync(store, waitId, actionKey, kind, path, ct, consume: false);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>
    /// Cancel the claim's unfinished wait and clear its grant. AdmissionCount stays put.
    /// Caller holds the transaction; this does not commit.
    /// </summary>
    public async Task ReleaseClaimReservationOnAsync(
        ICapacityRecoveryStore store, Guid taskId, AgentKind kind, string reason, CancellationToken ct,
        CapacityClaimReservation? reservation = null)
    {
        if (!store.Work.InTransaction)
            throw new InvalidOperationException("Capacity release requires an ambient transaction.");
        await store.TakeProviderLockAsync(kind, ct);
        var now = UtcNow();
        var state = await store.FindProviderStateAsync(kind, ct);
        if (state is not null)
            await store.ReloadAsync(state, ct);
        var key = $"task:{taskId:N}";
        var waits = await store.ListUnfinishedTaskWaitsAsync(taskId, key, kind, ct);
        foreach (var wait in waits)
        {
            await store.ReloadAsync(wait, ct);
            if (IsFinished(wait))
                continue;
            // Cancel only an ActionPending wait that has not yet named a launch session.
            if (wait.State != CapacityRecoveryWaitState.ActionPending || wait.LaunchSessionId is not null)
                continue;
            if (reservation is { } expected
                && (wait.Id != expected.WaitId || wait.ActionKey != expected.ActionKey
                    || (state?.GrantedWaitId == wait.Id && state.GrantVersion != expected.GrantVersion)))
                continue;
            // A changed action on this wait can belong to a different grant. Leave its wait
            // and grant together for the owner to redeem or retire under the provider lock.
            if (state?.GrantedWaitId == wait.Id && state.GrantedActionKey != wait.ActionKey)
                continue;
            wait.State = CapacityRecoveryWaitState.Canceled;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Canceled);
            wait.OutcomeReason = reason;
            wait.Version++;
            wait.UpdatedAt = now;
            if (state?.GrantedWaitId == wait.Id)
                ClearGrant(state, now);
        }

        await store.Work.SaveAsync(ct);
    }

    /// <summary>Class-4 backstop: a 7-8 leaf on a fresh context after the claim has been abandoned.</summary>
    public async Task ReleaseClaimReservationAsync(
        Guid taskId, AgentKind kind, string reason, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        await ReleaseClaimReservationOnAsync(store, taskId, kind, reason, ct);
        await tx.CommitAsync(ct);
    }

    private static void RejectDirtyLaunchRows(ICapacityRecoveryStore store)
    {
        if (store.HasDirtyLaunchRows())
            throw new InvalidOperationException("capacity consume with dirty task/agent/session rows");
    }

    public async Task<CapacityRecoveryWait> EnsureWaitAsync(CapacityWaitRegistration registration, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        try
        {
            var wait = await EnsureWaitCoreAsync(store, registration, UtcNow(), ct);
            await store.Work.SaveAsync(ct);
            return wait;
        }
        catch (Exception ex) when (store.IsSaveFailure(ex))
        {
            store.Work.Discard();
            return await store.SingleUnfinishedByConsumerKeyAsync(registration.ConsumerKey, ct);
        }
    }

    public Task<CapacityRecoveryWait> EnsureWaitOnAsync(
        ICapacityRecoveryStore store, CapacityWaitRegistration registration, CancellationToken ct) =>
        EnsureWaitCoreAsync(store, registration, UtcNow(), ct);

    /// <summary>End the previous task attempt's waits and release their provider grants.</summary>
    public async Task<int> SupersedeTaskWaitsOnAsync(
        ICapacityRecoveryStore store, Guid taskId, string reason, CancellationToken ct,
        (AgentKind Kind, string? Alias)? keep = null)
    {
        var key = $"task:{taskId:N}";
        var kinds = await store.ListTaskWaitKindsAsync(taskId, key, ct);
        var count = 0;
        foreach (var kind in kinds)
        {
            // Joins the caller's transaction when there is one; otherwise owns one per kind.
            await using var owned = await store.Work.BeginAsync(ct);
            // The shared save can flush a quota block or wall reroute along with the waits.
            await store.LockSupersedeRowsAsync(taskId, ct);
            await store.TakeProviderLockAsync(kind, ct);
            if (_landBoundary is not null)
                await _landBoundary.ReachedAsync("capacity-supersede-after-lock", taskId, Guid.Empty, ct);
            var waits = await store.ListSupersedableTaskWaitsAsync(taskId, key, kind, ct);
            var state = await store.FindProviderStateAsync(kind, ct);
            if (state is not null)
                await store.ReloadAsync(state, ct);
            var now = UtcNow();
            foreach (var wait in waits)
            {
                // This context may have read the wait before another consumer redeemed it.
                await store.ReloadAsync(wait, ct);
                if (IsFinished(wait) || (keep is { } candidate
                        && wait.ExecutionKind == candidate.Kind && wait.RequestedAlias == candidate.Alias))
                    continue;
                wait.State = CapacityRecoveryWaitState.Superseded;
                wait.Outcome = nameof(CapacityRecoveryWaitState.Superseded);
                wait.OutcomeReason = reason;
                wait.Version++;
                wait.UpdatedAt = now;
                if (state?.GrantedWaitId == wait.Id)
                    ClearGrant(state, now);
                count++;
                _logger.LogInformation(
                    "Capacity recovery superseded wait {WaitId} consumer {ConsumerKey} kind {Kind}: {Reason}",
                    wait.Id, wait.ConsumerKey, kind, reason);
            }
            await store.Work.SaveAsync(ct);
            await owned.CommitAsync(ct);
        }
        return count;
    }

    private static bool IsFinished(CapacityRecoveryWait wait) =>
        wait.State is CapacityRecoveryWaitState.Progressed or CapacityRecoveryWaitState.Canceled
            or CapacityRecoveryWaitState.Superseded or CapacityRecoveryWaitState.Exhausted;

    /// <summary>Bind a redeemed dispatch to the session whose transcript will confirm it.</summary>
    public async Task ReceiptDispatchOnAsync(
        ICapacityRecoveryStore store, Guid taskId, AgentKind kind, Guid launchedSessionId, CancellationToken ct)
    {
        CapacityRecoveryWait? wait = null;
        // Joins the caller's transaction when there is one (commit and dispose are then no-ops).
        await using var owned = await store.Work.BeginAsync(ct);
        try
        {
            await store.TakeProviderLockAsync(kind, ct);
            var key = $"task:{taskId:N}";
            wait = await store.FindAdmittedTaskWaitAsync(taskId, key, kind, ct);
            if (wait is not null)
            {
                await store.ReloadAsync(wait, ct);
                if (wait.State == CapacityRecoveryWaitState.Admitted)
                {
                    wait.SessionId = wait.LaunchSessionId = launchedSessionId;
                    wait.DispatchAttemptId = Guid.NewGuid();
                    wait.State = CapacityRecoveryWaitState.StartAccepted;
                    wait.Outcome = nameof(CapacityRecoveryWaitState.StartAccepted);
                    wait.OutcomeReason = nameof(CapacityRedemptionPath.Dispatch);
                    wait.Version++;
                    wait.UpdatedAt = UtcNow();
                    await store.Work.SaveAsync(ct);
                }
            }
            await owned.CommitAsync(ct);
        }
        catch
        {
            // Rollback does not undo EF's tracked changes. The dispatcher keeps this
            // context after a receipt failure, so abandon this receipt before releasing
            // the provider lock. A later unrelated save must not overwrite a supersede.
            if (wait is not null)
            {
                store.Detach(wait);
            }

            throw;
        }
    }

    /// <summary>Cancel a bounded batch of ended consumers before re-arming or granting.</summary>
    public async Task<int> CancelOrphanedWaitsAsync(CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
        var candidates = await store.ListOrphanCandidatesAsync(batch, ct);
        var count = 0;
        foreach (var group in candidates.GroupBy(w => w.ExecutionKind).OrderBy(g => g.Key))
        {
            await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
            await store.TakeProviderLockAsync(group.Key, ct);
            var ids = group.Select(w => w.Id).ToList();
            // Discovery is only a hint. Recheck both the wait and its owner after the lock.
            var waits = await store.ListOrphanedWaitsAsync(ids, ct);
            var state = await store.FindProviderStateAsync(group.Key, ct);
            var now = UtcNow();
            foreach (var wait in waits)
            {
                string? reason = null;
                if (wait.ConsumerKind == CapacityWaitConsumerKind.LiveSession)
                {
                    var session = await store.FindOrphanSessionAsync(wait, ct);
                    reason = session is null ? "owner-missing"
                        : session.Status is SessionStatus.Stopped or SessionStatus.Failed ? "session-ended" : null;
                }
                if (reason is null && (wait.TaskId is not null
                        || wait.ConsumerKind is CapacityWaitConsumerKind.QueuedTask or CapacityWaitConsumerKind.RoutingBlockedTask))
                {
                    var task = await store.FindOrphanTaskAsync(wait, ct);
                    reason = task is null ? "owner-missing"
                        : task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled
                            ? "task-terminal" : null;
                }
                if (reason is null)
                    continue;
                wait.State = CapacityRecoveryWaitState.Canceled;
                wait.Outcome = nameof(CapacityRecoveryWaitState.Canceled);
                wait.OutcomeReason = reason;
                wait.Version++;
                wait.UpdatedAt = now;
                if (state?.GrantedWaitId == wait.Id)
                    ClearGrant(state, now);
                count++;
                _logger.LogInformation(
                    "Capacity recovery canceled wait {WaitId} consumer {ConsumerKey} kind {Kind} blockedAt {BlockedAt:u} action {ActionOrdinal}: {Reason}",
                    wait.Id, wait.ConsumerKey, wait.ExecutionKind, wait.BlockedAt, wait.ActionOrdinal, reason);
            }
            await store.Work.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }
        return count;
    }

    private async Task<CapacityRecoveryWait> EnsureWaitCoreAsync(
        ICapacityRecoveryStore store, CapacityWaitRegistration registration, DateTime now, CancellationToken ct)
    {
        var existing = await store.FindUnfinishedByConsumerKeyAsync(registration.ConsumerKey, ct);
        if (existing is not null)
        {
            if (registration.HoldId is { } holdId)
                await LinkHoldAsync(store, existing, holdId, registration.HoldRevision, now, ct);
            ObserveImmediateClear(existing, registration, now);
            existing.UpdatedAt = now;
            return existing;
        }

        var wait = new CapacityRecoveryWait
        {
            Id = Guid.NewGuid(),
            ConsumerKind = registration.ConsumerKind,
            ConsumerKey = registration.ConsumerKey,
            BlockedAt = registration.BlockedAt == default ? now : registration.BlockedAt,
            AgentId = registration.AgentId,
            SessionId = registration.SessionId,
            SessionStartedAt = registration.SessionStartedAt,
            TaskId = registration.TaskId,
            TaskAttempt = registration.TaskAttempt,
            CardId = registration.CardId,
            RequestedKind = registration.RequestedKind,
            RequestedAlias = registration.RequestedAlias,
            ExecutionKind = registration.ExecutionKind,
            ActionOrdinal = 0,
            State = registration.HoldAlreadyCleared
                ? CapacityRecoveryWaitState.Ready
                : CapacityRecoveryWaitState.WaitingForHold,
            AdmissionCount = 0,
            Version = 1,
            RefusalDigest = registration.RefusalDigest,
            LatestClearObservedAt = registration.HoldAlreadyCleared ? now : null,
            ObservedClearCauses = registration.HoldAlreadyCleared
                ? registration.ClearCause?.ToString()
                : null,
            UpdatedAt = now,
        };
        wait.ActionKey = CapacityRecoveryPolicy.ActionKey(wait.Id, wait.ActionOrdinal);
        wait.DueAt = CapacityRecoveryPolicy.EligibleAt(
            wait.LatestClearObservedAt ?? wait.BlockedAt,
            wait.Id,
            wait.ActionOrdinal,
            Settings.JitterSeconds);
        store.AddWait(wait);
        if (registration.HoldId is { } newHold)
            await LinkHoldAsync(store, wait, newHold, registration.HoldRevision, now, ct);
        _logger.LogInformation(
            "Capacity wait registered {WaitId} consumer {Consumer} kind {Kind}",
            wait.Id, wait.ConsumerKey, wait.ExecutionKind);
        return wait;
    }

    public async Task PrepareNextAttemptAsync(Guid waitId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is null)
            return;
        await PrepareNextAttemptOnAsync(store, wait, ct);
        await store.Work.SaveAsync(ct);
    }

    public async Task MarkDeferredAsync(Guid waitId, string reason, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is null)
            return;
        var now = UtcNow();
        wait.State = CapacityRecoveryWaitState.Deferred;
        wait.Outcome = nameof(CapacityRecoveryWaitState.Deferred);
        wait.OutcomeReason = reason;
        wait.UpdatedAt = now;
        wait.Version++;
        var state = await store.FindProviderStateGrantingAsync(waitId, ct);
        if (state is not null)
            ClearGrant(state, now);
        await store.Work.SaveAsync(ct);
    }

    public async Task RequestRevalidationGrantAsync(Guid waitId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is null)
            return;
        wait.NeedsRevalidationGrant = true;
        wait.State = CapacityRecoveryWaitState.Admitted;
        wait.UpdatedAt = UtcNow();
        wait.Version++;
        await store.Work.SaveAsync(ct);
    }

    public async Task BumpWaveAsync(AgentKind kind, DateTime wallObservedAt, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await BumpWaveOnAsync(store, kind, wallObservedAt, ct);
    }

    /// <summary>
    /// Same-context wave bump for a caller that already holds the wait/hold rows. Uses the
    /// ambient transaction when present so the advisory lock lasts until that caller commits.
    /// </summary>
    public async Task BumpWaveOnAsync(ICapacityRecoveryStore store, AgentKind kind, DateTime wallObservedAt, CancellationToken ct)
    {
        // Joins the caller's transaction when there is one (commit and dispose are then no-ops).
        await using var owned = await store.Work.BeginAsync(ct);
        await store.TakeProviderLockAsync(kind, ct);
        var now = UtcNow();
        var state = await store.FindProviderStateAsync(kind, ct);
        if (state is null)
        {
            state = new CapacityRecoveryProviderState { Kind = kind, UpdatedAt = now };
            store.AddProviderState(state);
        }

        state.WaveRevision++;
        var floor = wallObservedAt.AddSeconds(Math.Max(1, Settings.AdmissionIntervalSeconds));
        if (state.NextAdmissionAt is null || state.NextAdmissionAt < floor)
            state.NextAdmissionAt = floor;
        if (state.GrantedWaitId is { } grantedId)
        {
            var wait = await store.FindWaitAsync(grantedId, ct);
            if (wait is not null && CapacityRecoveryPolicy.IsGrantCandidate(wait))
            {
                await RearmRevokedGrantOnAsync(store, wait, CapacityRecoveryGrantOrder.NewWallWaveReason, now, ct);
            }

            ClearGrant(state, now);
        }

        state.UpdatedAt = now;
        await store.Work.SaveAsync(ct);
        await owned.CommitAsync(ct);
    }

    public async Task<bool> TryClaimCountedSlotAsync(
        ICapacityRecoveryStore store,
        int maxConcurrent,
        bool retainedReturn,
        CancellationToken ct)
    {
        await store.TakeCountedTaskLockAsync(ct);
        var active = await store.CountActiveLocalTasksAsync(ct);
        if (active >= maxConcurrent)
            return false;
        return true;
    }

    public async Task<CapacityRecoveryWait?> FindUnfinishedAsync(string consumerKey, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        return await store.FindUnfinishedByConsumerKeyAsync(consumerKey, ct);
    }

    public async Task ObserveTranscriptAsync(
        Guid sessionId, string kind, bool isApiError, CancellationToken ct, long? sequence = null,
        string? stopReason = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindUnfinishedBySessionAsync(sessionId, ct);
        if (wait is null)
            return;
        if (kind == TranscriptKinds.UserPrompt || kind == TranscriptKinds.QueuedUserPrompt)
        {
            if (sequence is long seq)
                await ConfirmPromptOnAsync(store, wait, seq, ct);
            return;
        }
        if (TranscriptKinds.IsReportBoundary(kind, stopReason) && !isApiError)
        {
            wait.State = CapacityRecoveryWaitState.Progressed;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Progressed);
            wait.UpdatedAt = UtcNow();
            wait.Version++;
            await RecordLifecycleOnAsync(store, wait, "Capacity recovery progressed after successful work turn.", ct);
            await store.Work.SaveAsync(ct);
        }
    }

    public async Task ConfirmPromptAsync(Guid waitId, long sequence, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is null)
            return;
        await ConfirmPromptOnAsync(store, wait, sequence, ct);
    }

    private async Task ConfirmPromptOnAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, long sequence, CancellationToken ct)
    {
        if (wait.State is not (CapacityRecoveryWaitState.Admitted
            or CapacityRecoveryWaitState.StartAccepted
            or CapacityRecoveryWaitState.Running
            or CapacityRecoveryWaitState.PromptConfirmed))
            return;
        wait.ConfirmedPromptSequence = sequence;
        wait.State = CapacityRecoveryWaitState.PromptConfirmed;
        wait.Outcome = nameof(CapacityRecoveryWaitState.PromptConfirmed);
        wait.UpdatedAt = UtcNow();
        wait.Version++;
        await RecordLifecycleOnAsync(store, wait, $"Auto-resumed after capacity recovery; prompt sequence {sequence} confirmed.", ct);
        await store.Work.SaveAsync(ct);
    }

    public async Task MarkProgressedAsync(Guid waitId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is null)
            return;
        if (wait.State is CapacityRecoveryWaitState.Canceled
            or CapacityRecoveryWaitState.Superseded
            or CapacityRecoveryWaitState.Progressed)
            return;
        wait.State = CapacityRecoveryWaitState.Progressed;
        wait.Outcome = nameof(CapacityRecoveryWaitState.Progressed);
        wait.UpdatedAt = UtcNow();
        wait.Version++;
        await RecordLifecycleOnAsync(store, wait, "Capacity recovery progressed after successful work turn.", ct);
        await store.Work.SaveAsync(ct);
    }

    public async Task RecordLifecycleAsync(Guid waitId, string message, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var wait = await store.FindWaitAsync(waitId, ct);
        if (wait is null)
            return;
        await RecordLifecycleOnAsync(store, wait, message, ct);
        await store.Work.SaveAsync(ct);
    }

    public async Task StampQueueActionAsync(Guid messageId, Guid waitId, string actionKey, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var message = await store.FindMessageAsync(messageId, ct);
        var wait = await store.FindWaitAsync(waitId, ct);
        if (message is null || wait is null)
            return;
        var existing = await store.FindOtherMessageWithActionKeyAsync(actionKey, messageId, ct);
        if (existing is not null)
            return;
        message.CapacityRecoveryActionKey = actionKey;
        message.CapacityWaitId = waitId;
        message.CapacityWaitVersion = wait.Version;
        wait.SelectedMessageId = message.Id;
        wait.UpdatedAt = UtcNow();
        await store.Work.SaveAsync(ct);
    }

    public async Task<int> ReconcileCompatibilityAsync(CancellationToken ct)
    {
        var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var cursor = await store.FindCompatibilityCursorAsync(ct);
        var afterKey = cursor?.OutcomeReason ?? "";
        var now = UtcNow();

        var sessionCandidates = await store.ListCompatibilitySessionKeysAsync(ct);
        var taskCandidates = await store.ListCompatibilityTaskKeysAsync(ct);
        var agentCandidates = await store.ListCompatibilityAgentKeysAsync(ct);

        var keys = sessionCandidates.Concat(taskCandidates).Concat(agentCandidates)
            .Distinct()
            .OrderBy(k => k, StringComparer.Ordinal)
            .Where(k => string.CompareOrdinal(k, afterKey) > 0)
            .Take(batch)
            .ToList();

        var processed = 0;
        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();
            var existing = await store.FindUnfinishedByConsumerKeyAsync(key, ct);
            if (existing is not null)
            {
                existing.CompatibilityResult ??= CapacityRecoveryCompatibilityResult.Linked;
                existing.CompatibilityVersion = Math.Max(existing.CompatibilityVersion, 1);
                processed++;
                continue;
            }

            if (key.StartsWith("session:", StringComparison.Ordinal)
                && Guid.TryParse(key["session:".Length..], out var sessionId))
            {
                var wall = await store.FindCompatibilityWallAsync(sessionId, ct);
                var heldQueue = await store.HasHeldQueueAsync(sessionId, ct);
                if (wall is null && !heldQueue)
                {
                    processed++;
                    continue;
                }

                var session = await store.GetSessionUntrackedAsync(sessionId, ct);
                var wait = await EnsureWaitCoreAsync(store, new CapacityWaitRegistration
                {
                    ConsumerKey = key,
                    ConsumerKind = CapacityWaitConsumerKind.LiveSession,
                    ExecutionKind = session.AgentKind,
                    RequestedKind = session.AgentKind,
                    SessionId = sessionId,
                    SessionStartedAt = session.StartedAt,
                    HoldAlreadyCleared = true,
                    BlockedAt = session.StartedAt,
                }, now, ct);
                wait.CompatibilityResult = CapacityRecoveryCompatibilityResult.LegacyAvailable;
                wait.CompatibilityVersion = 1;
                processed++;
            }
            else if (key.StartsWith("task:", StringComparison.Ordinal)
                && Guid.TryParse(key["task:".Length..], out var taskId))
            {
                var task = await store.FindTaskUntrackedAsync(taskId, ct);
                if (task is null
                    || task.Status is AgentTaskStatus.Failed or AgentTaskStatus.Succeeded or AgentTaskStatus.Canceled)
                {
                    processed++;
                    continue;
                }

                var wait = await EnsureWaitCoreAsync(store, new CapacityWaitRegistration
                {
                    ConsumerKey = key,
                    ConsumerKind = CapacityWaitConsumerKind.QueuedTask,
                    ExecutionKind = task.AgentKind,
                    RequestedKind = task.AgentKind,
                    TaskId = task.Id,
                    SessionId = task.AgentSessionId,
                    HoldAlreadyCleared = true,
                    BlockedAt = task.CreatedAt,
                }, now, ct);
                wait.CompatibilityResult = CapacityRecoveryCompatibilityResult.LegacyAvailable;
                wait.CompatibilityVersion = 1;
                processed++;
            }
            else
            {
                processed++;
            }
        }

        if (cursor is null)
        {
            cursor = new CapacityRecoveryWait
            {
                Id = Guid.NewGuid(),
                ConsumerKey = CompatibilityCursorKey,
                ConsumerKind = CapacityWaitConsumerKind.LiveSession,
                ExecutionKind = AgentKind.ClaudeCode,
                State = CapacityRecoveryWaitState.Progressed,
                BlockedAt = now,
                ActionKey = CompatibilityCursorKey,
                UpdatedAt = now,
                Version = 1,
            };
            store.AddWait(cursor);
        }

        cursor.OutcomeReason = keys.Count == 0 ? afterKey : keys[^1];
        cursor.CompatibilityVersion++;
        cursor.UpdatedAt = now;
        await store.Work.SaveAsync(ct);
        return processed;
    }

    private static async Task RecordLifecycleOnAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, string message, CancellationToken ct)
    {
        var already = await store.HasLifecycleIncidentAsync(message, wait, ct);
        if (already)
            return;
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = wait.AgentId,
            SessionId = wait.SessionId,
            Kind = AgentIncidentKind.CapacityRecovery,
            Severity = AlertSeverity.Warning,
            Message = message,
            CreatedAt = DateTime.UtcNow,
        });
    }

    private bool StillHoldsGrant(CapacityRecoveryWait wait, CapacityRecoveryProviderState state, DateTime now)
    {
        // A disappeared consumer cannot redeem or release its grant. Bound that handoff
        // even for receipt-backed revalidation, which deliberately spends no new attempt.
        if (GrantExpired(state, now))
            return false;
        if (wait.Version != state.ExpectedWaitVersion && !CapacityRecoveryPolicy.IsGrantCandidate(wait))
            return false;
        if (wait.State is CapacityRecoveryWaitState.Canceled
            or CapacityRecoveryWaitState.Superseded
            or CapacityRecoveryWaitState.Exhausted
            or CapacityRecoveryWaitState.Reheld
            or CapacityRecoveryWaitState.Progressed)
            return false;
        if (wait.State == CapacityRecoveryWaitState.Deferred)
            return false;
        return CapacityRecoveryPolicy.IsGrantCandidate(wait) || wait.State == CapacityRecoveryWaitState.ActionPending;
    }

    private bool GrantExpired(CapacityRecoveryProviderState state, DateTime now) =>
        state.GrantedAt is not { } grantedAt
        || now - grantedAt >= CapacityRecoveryPolicy.StalledAdmissionTimeout(Settings.AdmissionIntervalSeconds);

    private async Task RecordRevokedGrantAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait? wait, CapacityRecoveryProviderState state,
        DateTime now, CancellationToken ct)
    {
        if (wait is null)
            return;
        if (GrantExpired(state, now) && CapacityRecoveryPolicy.IsGrantCandidate(wait))
        {
            await RearmRevokedGrantOnAsync(store, wait, CapacityRecoveryGrantOrder.GrantExpiredReason, now, ct);
        }
        else if (wait.State is CapacityRecoveryWaitState.ActionPending or CapacityRecoveryWaitState.Ready
            or CapacityRecoveryWaitState.Admitted)
        {
            wait.State = CapacityRecoveryWaitState.Deferred;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Deferred);
            wait.OutcomeReason ??= "grant-revoked";
            wait.UpdatedAt = now;
            wait.Version++;
        }

        ClearGrant(state, now);
    }

    private async Task RearmRevokedGrantOnAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, string reason, DateTime now, CancellationToken ct)
    {
        // An expired handoff did not execute anything and spends no admission. Keep an
        // already admitted action's receipts/key for revalidation, never replay its work.
        if (wait.NeedsRevalidationGrant)
        {
            wait.UpdatedAt = now;
            wait.Version++;
        }
        else
        {
            await PrepareNextAttemptOnAsync(store, wait, ct);
        }

        if (wait.State == CapacityRecoveryWaitState.Exhausted)
            return;
        wait.DueAt = now + CapacityRecoveryPolicy.StalledAdmissionTimeout(Settings.AdmissionIntervalSeconds);
        wait.Outcome = wait.State.ToString();
        wait.OutcomeReason = reason;
    }

    private void AdvanceProviderClock(CapacityRecoveryProviderState state, string actionKey, DateTime now)
    {
        state.LastActionKey = actionKey;
        state.LastActionAt = now;
        state.NextAdmissionAt = now.AddSeconds(Math.Max(1, Settings.AdmissionIntervalSeconds));
        ClearGrant(state, now);
    }

    private static void ClearGrant(CapacityRecoveryProviderState state, DateTime now)
    {
        state.GrantedWaitId = null;
        state.GrantedActionKey = null;
        state.GrantedAt = null;
        state.UpdatedAt = now;
    }

    private async Task<CapacityRedemption> DeferRedemptionAsync(
        ICapacityRecoveryStore store,
        CapacityRecoveryWait wait,
        CapacityRecoveryProviderState state,
        string reason,
        DateTime now,
        CancellationToken ct)
    {
        wait.State = CapacityRecoveryWaitState.Deferred;
        wait.Outcome = nameof(CapacityRecoveryWaitState.Deferred);
        wait.OutcomeReason = reason;
        wait.UpdatedAt = now;
        wait.Version++;
        ClearGrant(state, now);
        await store.Work.SaveAsync(ct);
        return CapacityRedemption.Defer(reason);
    }

    private static async Task LinkHoldAsync(
        ICapacityRecoveryStore store,
        CapacityRecoveryWait wait,
        Guid holdId,
        int revision,
        DateTime now,
        CancellationToken ct)
    {
        var existing = await store.FindLinkAsync(wait.Id, holdId, ct);
        if (existing is null)
        {
            store.AddLink(new CapacityRecoveryWaitHold
            {
                WaitId = wait.Id,
                HoldId = holdId,
                ObservedRevision = revision,
            });
        }
        else
        {
            existing.ObservedRevision = revision;
        }

        var hold = await store.FindHoldAsync(holdId, ct);
        if (hold is { ClearedAt: not null })
        {
            wait.LatestClearObservedAt = hold.ClearedAt;
            wait.ObservedClearCauses = MergeCause(wait.ObservedClearCauses, hold.ClearCause);
            if (wait.State == CapacityRecoveryWaitState.WaitingForHold)
                wait.State = CapacityRecoveryWaitState.Ready;
            var link = await store.FindLinkAsync(wait.Id, holdId, ct);
            if (link is not null && link.ReleaseAcknowledgedAt is null)
                link.ReleaseAcknowledgedAt = now;
        }
    }

    private static void ObserveImmediateClear(CapacityRecoveryWait wait, CapacityWaitRegistration registration, DateTime now)
    {
        if (!registration.HoldAlreadyCleared)
            return;
        wait.LatestClearObservedAt = now;
        wait.ObservedClearCauses = MergeCause(wait.ObservedClearCauses, registration.ClearCause);
        if (wait.State == CapacityRecoveryWaitState.WaitingForHold)
            wait.State = CapacityRecoveryWaitState.Ready;
    }

    private static string? MergeCause(string? existing, ModelAvailabilityClearCause? cause)
    {
        if (cause is null)
            return existing;
        var token = cause.Value.ToString();
        if (string.IsNullOrEmpty(existing))
            return token;
        if (existing.Split(',').Contains(token, StringComparer.Ordinal))
            return existing;
        return existing + "," + token;
    }

    private async Task RearmStalledAdmissionsAsync(CancellationToken ct)
    {
        var cutoff = UtcNow() - CapacityRecoveryPolicy.StalledAdmissionTimeout(Settings.AdmissionIntervalSeconds);
        var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        var stalled = await store.ListStalledAdmissionsAsync(cutoff, batch, ct);
        foreach (var candidate in stalled)
        {
            ct.ThrowIfCancellationRequested();
            // Discovery is only a hint. Re-read under the same provider transaction as
            // grant/redeem/wave so a concurrent sweep cannot re-arm a stale admission.
            await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
            await store.TakeProviderLockAsync(candidate.ExecutionKind, ct);
            var wait = await store.FindWaitAsync(candidate.Id, ct);
            if (wait is null || wait.State != CapacityRecoveryWaitState.Admitted
                || wait.NeedsRevalidationGrant || wait.UpdatedAt > cutoff)
                continue;
            if (CapacityRecoveryPolicy.HasExecutionReceipt(wait))
            {
                wait.NeedsRevalidationGrant = true;
                wait.State = CapacityRecoveryWaitState.Admitted;
                wait.UpdatedAt = UtcNow();
                wait.Version++;
                _logger.LogInformation(
                    "Capacity recovery re-arm revalidation wait {WaitId} action {ActionKey}",
                    wait.Id, wait.ActionKey);
            }
            else
            {
                await PrepareNextAttemptOnAsync(store, wait, ct);
                _logger.LogInformation(
                    "Capacity recovery re-arm next attempt wait {WaitId} action {ActionKey}",
                    wait.Id, wait.ActionKey);
            }

            await store.Work.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }
    }

    private async Task PrepareNextAttemptOnAsync(ICapacityRecoveryStore store, CapacityRecoveryWait wait, CancellationToken ct)
    {
        if (wait.State == CapacityRecoveryWaitState.Exhausted)
            return;
        var now = UtcNow();
        if (CapacityRecoveryPolicy.AttemptWouldExhaust(wait.AdmissionCount, MaxAttempts))
        {
            wait.State = CapacityRecoveryWaitState.Exhausted;
            wait.Outcome = nameof(CapacityRecoveryWaitState.Exhausted);
            wait.OutcomeReason = "max-episode-attempts";
            wait.UpdatedAt = now;
            wait.Version++;
            return;
        }

        var previousActionKey = wait.ActionKey;
        wait.ActionOrdinal++;
        wait.ActionKey = CapacityRecoveryPolicy.ActionKey(wait.Id, wait.ActionOrdinal);
        wait.State = CapacityRecoveryWaitState.Ready;
        wait.NeedsRevalidationGrant = false;
        wait.UpdatedAt = now;
        wait.Version++;
        wait.DueAt = CapacityRecoveryPolicy.EligibleAt(
            wait.LatestClearObservedAt ?? wait.BlockedAt,
            wait.Id,
            wait.ActionOrdinal,
            Settings.JitterSeconds);

        // Queue keys redeem the next action and must move atomically with it. Session
        // keys instead record the last launch: leave them stale so the supervisor's
        // duplicate-launch guard permits this new action.
        var messages = await store.ListMessagesWithActionKeyAsync(previousActionKey, ct);
        foreach (var message in messages)
        {
            message.CapacityRecoveryActionKey = wait.ActionKey;
            message.CapacityWaitVersion = wait.Version;
        }
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}

public readonly record struct CapacityRedemption(bool Ok, bool Deferred, string? Reason, int AdmissionCount, bool Revalidation)
{
    public int? GrantVersion { get; init; }
    public static CapacityRedemption Accepted(int count, bool revalidation) =>
        new(true, false, null, count, revalidation);

    public static CapacityRedemption Refused(string reason) =>
        new(false, false, reason, 0, false);

    public static CapacityRedemption Defer(string reason) =>
        new(false, true, reason, 0, false);
}

public readonly record struct CapacityClaimReservation(Guid WaitId, string ActionKey, int GrantVersion);

public enum CapacityRedemptionPath
{
    Queue = 0,
    Start = 1,
    Dispatch = 2,
}
