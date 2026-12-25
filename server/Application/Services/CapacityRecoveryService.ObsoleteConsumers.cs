using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class CapacityRecoveryService
{
    private int DeliveryAttemptCap =>
        Math.Max(1, _supervision.DeliveryVerification.MaxDeliveryAttempts);

    /// <summary>
    /// Retire a canceled or parked queue selection without ending the wait, and supersede a
    /// standing wait whose accepted generation was replaced. Bounded per path. Busy locks defer.
    /// </summary>
    private async Task ReconcileObsoleteConsumersAsync(CancellationToken ct)
    {
        await ReconcileObsoleteQueueSelectionsAsync(ct);
        await ReconcileObsoleteStandingConsumersAsync(ct);
    }

    private async Task ReconcileObsoleteQueueSelectionsAsync(CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
        var cap = DeliveryAttemptCap;
        List<QueueCleanupCandidate> candidates;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
            candidates = await DiscoverObsoleteQueueSelectionsAsync(store, batch, cap, ct);
        }

        var detached = 0;
        var deferred = 0;
        var busy = 0;
        long gateHoldMs = 0;
        if (candidates.Count == 0)
        {
            LogQueueCleanup(0, 0, 0, 0, started.ElapsedMilliseconds, 0);
            return;
        }

        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (_landBoundary is not null)
                    await _landBoundary.ReachedAsync(
                        "capacity-obsolete-after-discovery", candidate.WaitId, candidate.MessageId, ct);

                var gate = queue.GetLock(candidate.SessionId);
                if (!await gate.WaitAsync(0, ct))
                {
                    busy++;
                    continue;
                }

                var held = Stopwatch.StartNew();
                try
                {
                    var outcome = await DetachObsoleteSelectionAsync(candidate, cap, ct);
                    if (outcome == CleanupOutcome.Detached)
                        detached++;
                    else if (outcome == CleanupOutcome.Busy)
                        busy++;
                    else
                        deferred++;
                }
                finally
                {
                    gateHoldMs += held.ElapsedMilliseconds;
                    gate.Release();
                }
            }
        }

        LogQueueCleanup(candidates.Count, detached, deferred, busy, started.ElapsedMilliseconds, gateHoldMs);
    }

    private async Task<CleanupOutcome> DetachObsoleteSelectionAsync(
        QueueCleanupCandidate candidate, int cap, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        try
        {
            if (!await store.TryLockMessageNoWaitAsync(candidate.MessageId, ct))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Busy;
            }

            var message = await store.FindMessageUntrackedAsync(candidate.MessageId, ct);
            if (!MessageIsObsolete(message, candidate.WaitId, candidate.ActionKey, candidate.SessionId, cap))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            var reason = message!.Status == QueuedMessageStatus.Canceled
                ? "selected-message-canceled"
                : "selected-message-parked";
            var cleared = await store.ClearObsoleteMessageSelectionAsync(
                message.Id, candidate.WaitId, candidate.ActionKey, candidate.SessionId, cap, ct);
            if (cleared != 1)
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            if (!await store.TryTakeProviderLockAsync(candidate.Kind, ct))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Busy;
            }

            var wait = await store.FindWaitUntrackedAsync(candidate.WaitId, ct);
            if (wait is null || IsFinished(wait) || wait.Version != candidate.Version
                || wait.ActionKey != candidate.ActionKey || wait.SelectedMessageId != candidate.MessageId
                || HasIndependentConsumer(wait) || await HasRedeemableTaskAsync(store, wait, ct))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            wait = await store.FindWaitUntrackedAsync(candidate.WaitId, ct);
            if (wait is null || IsFinished(wait) || wait.Version != candidate.Version
                || wait.ActionKey != candidate.ActionKey || wait.SelectedMessageId != candidate.MessageId
                || HasIndependentConsumer(wait))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            // After the reread that feeds the compare-and-set, so a progress write
            // here is the race the version predicate exists to lose.
            if (_landBoundary is not null)
                await _landBoundary.ReachedAsync(
                    "capacity-obsolete-before-finish", wait.Id, candidate.MessageId, ct);

            var now = UtcNow();
            var nextOrdinal = wait.ActionOrdinal + 1;
            var nextKey = CapacityRecoveryPolicy.ActionKey(wait.Id, nextOrdinal);
            var moveToReady = wait.State is CapacityRecoveryWaitState.ActionPending
                    or CapacityRecoveryWaitState.Admitted
                    or CapacityRecoveryWaitState.Ready
                || (wait.State == CapacityRecoveryWaitState.Deferred && wait.OutcomeReason == "grant-revoked");
            var nextState = moveToReady ? CapacityRecoveryWaitState.Ready : wait.State;
            var eligible = CapacityRecoveryPolicy.EligibleAt(
                wait.LatestClearObservedAt ?? wait.BlockedAt, wait.Id, nextOrdinal, Settings.JitterSeconds);
            var due = moveToReady
                ? wait.DueAt is { } oldDue && oldDue > eligible ? oldDue : eligible
                : wait.DueAt;
            var updated = await store.FinishObsoleteSelectionAsync(
                wait, candidate.Version, candidate.ActionKey, candidate.MessageId, nextOrdinal, nextKey, now, nextState,
                reason, due, ct);
            if (updated != 1)
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            var provider = await store.FindProviderStateAsync(candidate.Kind, ct);
            if (provider is { GrantedWaitId: { } granted, GrantedActionKey: { } grantedKey }
                && granted == wait.Id && grantedKey == candidate.ActionKey)
                ClearGrant(provider, now);
            await store.Work.SaveAsync(ct);
            try
            {
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (!store.IsLockNotAvailable(ex) && ex is not OperationCanceledException)
            {
                // The detach and the wait reset are one transaction. A commit fault must
                // leave the selection, the message key, and the grant for the next pass.
                await tx.RollbackAsync(ct);
                _logger.LogWarning(
                    ex,
                    "Capacity obsolete selection commit failed wait {WaitId} message {MessageId}",
                    wait.Id, candidate.MessageId);
                return CleanupOutcome.Deferred;
            }

            _logger.LogInformation(
                "Capacity obsolete selection detached wait {WaitId} message {MessageId} action {ActionKey} reason {Reason}",
                wait.Id, candidate.MessageId, candidate.ActionKey, reason);
            return CleanupOutcome.Detached;
        }
        catch (Exception ex) when (store.IsLockNotAvailable(ex))
        {
            await tx.RollbackAsync(ct);
            return CleanupOutcome.Busy;
        }
    }

    private async Task ReconcileObsoleteStandingConsumersAsync(CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var batch = Math.Clamp(Settings.ReconciliationBatchSize, 1, 1000);
        List<StandingCleanupCandidate> candidates;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
            candidates = await DiscoverReplacedStandingConsumersAsync(store, batch, ct);
        }

        var superseded = 0;
        var deferred = 0;
        var busy = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (_landBoundary is not null)
                await _landBoundary.ReachedAsync(
                    "capacity-obsolete-after-discovery", candidate.WaitId, Guid.Empty, ct);
            var outcome = await SupersedeStandingConsumerAsync(candidate, ct);
            if (outcome == CleanupOutcome.Detached)
                superseded++;
            else if (outcome == CleanupOutcome.Busy)
                busy++;
            else
                deferred++;
        }

        _logger.LogInformation(
            "Capacity obsolete standing scanned {Scanned} superseded {Superseded} deferred {Deferred} busy {Busy} elapsed {ElapsedMs}",
            candidates.Count, superseded, deferred, busy, started.ElapsedMilliseconds);
    }

    private async Task<CleanupOutcome> SupersedeStandingConsumerAsync(
        StandingCleanupCandidate candidate, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICapacityRecoveryStore>();
        await using var tx = await store.Work.BeginAsync(ct, joinExisting: false);
        try
        {
            if (!await store.TryLockRowNoWaitAsync("AgentSessions", candidate.SessionId, ct))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Busy;
            }

            if (!await store.TryLockRowNoWaitAsync("Agents", candidate.AgentId, ct))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Busy;
            }

            var agent = await store.FindAgentUntrackedAsync(candidate.AgentId, ct);
            var session = await store.FindSessionUntrackedAsync(candidate.SessionId, ct);
            if (agent is null || session is null || agent.IsPoolDelegate
                || !string.Equals(agent.PersistentSessionId, session.Id.ToString("D"), StringComparison.Ordinal))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            var ownership = await new StandingSessionOwnership(store.StandingOwnership).ResolveAsync(session, ct);
            if (ownership.Owner != agent.Id)
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            var wait = await store.FindWaitUntrackedAsync(candidate.WaitId, ct);
            if (!StandingReplacementHolds(wait, candidate, session))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            if (!await store.TryTakeProviderLockAsync(candidate.Kind, ct))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Busy;
            }

            wait = await store.FindWaitUntrackedAsync(candidate.WaitId, ct);
            if (wait is null || !StandingReplacementHolds(wait, candidate, session))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            wait = await store.FindWaitUntrackedAsync(candidate.WaitId, ct);
            if (wait is null || !StandingReplacementHolds(wait, candidate, session))
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            // After the reread that feeds the compare-and-set, so a progress write
            // here is the race the version predicate exists to lose.
            if (_landBoundary is not null)
                await _landBoundary.ReachedAsync(
                    "capacity-obsolete-before-finish", wait.Id, Guid.Empty, ct);

            var now = UtcNow();
            var updated = await store.SupersedeStandingWaitAsync(wait, candidate.Version, candidate.ActionKey, now, ct);
            if (updated != 1)
            {
                await tx.RollbackAsync(ct);
                return CleanupOutcome.Deferred;
            }

            var provider = await store.FindProviderStateAsync(candidate.Kind, ct);
            if (provider is { GrantedWaitId: { } granted, GrantedActionKey: { } grantedKey }
                && granted == wait.Id && grantedKey == candidate.ActionKey)
                ClearGrant(provider, now);
            await store.Work.SaveAsync(ct);
            await tx.CommitAsync(ct);
            _logger.LogInformation(
                "Capacity obsolete standing superseded wait {WaitId} agent {AgentId} session {SessionId}",
                wait.Id, candidate.AgentId, candidate.SessionId);
            return CleanupOutcome.Detached;
        }
        catch (Exception ex) when (store.IsLockNotAvailable(ex))
        {
            await tx.RollbackAsync(ct);
            return CleanupOutcome.Busy;
        }
    }

    private static async Task<List<QueueCleanupCandidate>> DiscoverObsoleteQueueSelectionsAsync(
        ICapacityRecoveryStore store, int batch, int cap, CancellationToken ct)
    {
        var rows = await store.ListObsoleteQueueSelectionsAsync(batch, cap, ct);

        var matched = new List<QueueCleanupCandidate>(rows.Count);
        foreach (var row in rows)
        {
            if (!SessionMatchesWait(row.WaitSessionId, row.ConsumerKey, row.MessageSessionId))
                continue;
            matched.Add(new QueueCleanupCandidate(
                row.Id, row.Version, row.ActionKey, row.ExecutionKind, row.MessageId,
                row.MessageSessionId, row.BlockedAt, row.ConsumerKey));
        }

        return matched;
    }

    private static async Task<List<StandingCleanupCandidate>> DiscoverReplacedStandingConsumersAsync(
        ICapacityRecoveryStore store, int batch, CancellationToken ct)
    {
        var waits = await store.ListStandingStartWaitsAsync(ct);
        if (waits.Count == 0)
            return [];

        var agentIds = new HashSet<Guid>();
        foreach (var wait in waits)
        {
            if (wait.AgentId is { } id)
                agentIds.Add(id);
            else if (TryParseAgentKey(wait.ConsumerKey, out var parsed))
                agentIds.Add(parsed);
        }

        var agents = await store.ListStandingAgentPointersAsync(agentIds, ct);
        var pointers = new Dictionary<Guid, Guid>();
        foreach (var agent in agents)
        {
            if (Guid.TryParse(agent.PersistentSessionId, out var sessionId))
                pointers[agent.Id] = sessionId;
        }

        var sessions = await store.ListStandingSessionsAsync(pointers, ct);

        var found = new List<StandingCleanupCandidate>();
        foreach (var wait in waits.OrderBy(w => w.BlockedAt).ThenBy(w => w.Id))
        {
            var agentId = wait.AgentId ?? (TryParseAgentKey(wait.ConsumerKey, out var parsed) ? parsed : Guid.Empty);
            if (agentId == Guid.Empty || !pointers.TryGetValue(agentId, out var sessionId))
                continue;
            if (!sessions.TryGetValue(sessionId, out var session))
                continue;
            if (!IsStandingReplacement(
                    wait.SessionId, wait.SessionStartedAt, wait.BlockedAt, wait.Id, session.Id,
                    session.StartedAt, session.CapacityRecoveryActionKey))
                continue;
            found.Add(new StandingCleanupCandidate(
                wait.Id, wait.Version, wait.ActionKey, wait.ExecutionKind, agentId, sessionId,
                wait.BlockedAt, wait.SessionId, wait.SessionStartedAt));
            if (found.Count == batch)
                break;
        }

        return found;
    }

    private async Task<bool> ObsoleteSelectionAttachedAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, CancellationToken ct)
    {
        if (!IsQueueConsumer(wait) || wait.SelectedMessageId is not { } selected || HasIndependentConsumer(wait))
            return false;
        if (await HasRedeemableTaskAsync(store, wait, ct))
            return false;
        var sessionId = ResolveQueueSessionId(wait);
        if (sessionId is null)
            return false;
        var cap = DeliveryAttemptCap;
        return await store.SelectedMessageIsObsoleteAsync(selected, sessionId, wait, cap, ct);
    }

    private async Task<bool> DemandIsProvenAbsentAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, DateTime now, CancellationToken ct)
    {
        if (!CapacityRecoveryPolicy.IsGrantCandidate(wait) || !IsQueueConsumer(wait) || HasIndependentConsumer(wait))
            return false;
        if (await HasRedeemableTaskAsync(store, wait, ct))
            return false;
        var sessionId = ResolveQueueSessionId(wait);
        if (sessionId is null)
            return false;
        if (await SelectionIsConservativeAsync(store, wait, ct))
            return false;
        return !await HasDeliverableDemandAsync(store, wait, sessionId.Value, now, ct);
    }

    private async Task<bool> ApplyDemandLossAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, DateTime now, CancellationToken ct)
    {
        var updated = await store.MarkQueueDemandLostAsync(wait, now, ct);
        if (updated != 1)
            return false;
        _logger.LogInformation(
            "Capacity queue demand lost wait {WaitId} action {ActionKey}",
            wait.Id, wait.ActionKey);
        return true;
    }

    private async Task<bool> HasDeliverableDemandAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, Guid sessionId, DateTime now, CancellationToken ct)
    {
        var cap = DeliveryAttemptCap;
        var sessionStarted = await store.GetSessionStartedAtAsync(sessionId, ct);
        var rows = await store.ListDeliverableDemandAsync(sessionId, wait, now, cap, ct);
        return rows.Any(m => m.DeferredFromRunAttemptId == null
            || m.MaintenanceAcceptedStartedAt is null
            || SessionGeneration.Equal(m.MaintenanceAcceptedStartedAt, sessionStarted));
    }

    private static async Task<bool> SelectionIsConservativeAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, CancellationToken ct)
    {
        if (wait.SelectedMessageId is not { } selected)
            return false;
        var row = await store.FindSelectedMessageAsync(selected, ct);
        if (row is null)
            return true;
        return row.Status == QueuedMessageStatus.Sent
            || (row.Origin != QueuedMessageOrigin.Channel && row.Origin != QueuedMessageOrigin.Scheduled);
    }

    private static async Task<bool> HasRedeemableTaskAsync(
        ICapacityRecoveryStore store, CapacityRecoveryWait wait, CancellationToken ct)
    {
        if (wait.TaskId is not { } taskId)
            return false;
        return await store.HasRedeemableTaskAsync(taskId, ct);
    }

    private static bool MessageIsObsolete(
        SessionQueuedMessage? message, Guid waitId, string actionKey, Guid sessionId, int cap) =>
        message is not null
        && message.AgentSessionId == sessionId
        && message.CapacityWaitId == waitId
        && message.CapacityRecoveryActionKey == actionKey
        && message.Origin is QueuedMessageOrigin.Channel or QueuedMessageOrigin.Scheduled
        && (message.Status == QueuedMessageStatus.Canceled
            || (message.Status == QueuedMessageStatus.Pending && message.DeliveryAttempts >= cap));

    private static bool HasIndependentConsumer(CapacityRecoveryWait wait) =>
        wait.LaunchSessionId is not null
        || wait.LaunchReceipt is not null
        || wait.DispatchAttemptId is not null
        || wait.ConfirmedPromptSequence is not null
        || wait.State == CapacityRecoveryWaitState.PromptConfirmed;

    private static bool IsQueueConsumer(CapacityRecoveryWait wait) =>
        wait.ConsumerKind is CapacityWaitConsumerKind.LiveSession or CapacityWaitConsumerKind.PendingQueue;

    private static Guid? ResolveQueueSessionId(CapacityRecoveryWait wait)
    {
        if (wait.SessionId is { } sessionId)
            return sessionId;
        return TryParseSessionKey(wait.ConsumerKey, out var parsed) ? parsed : null;
    }

    private static bool SessionMatchesWait(Guid? waitSessionId, string consumerKey, Guid messageSessionId)
    {
        if (waitSessionId is { } sessionId)
            return sessionId == messageSessionId;
        return TryParseSessionKey(consumerKey, out var parsed) && parsed == messageSessionId;
    }

    private static bool StandingReplacementHolds(
        CapacityRecoveryWait? wait, StandingCleanupCandidate candidate, AgentSession session)
    {
        if (wait is null || IsFinished(wait) || wait.Version != candidate.Version || wait.ActionKey != candidate.ActionKey)
            return false;
        if (wait.ConsumerKind != CapacityWaitConsumerKind.StandingStart || HasIndependentConsumer(wait))
            return false;
        return IsStandingReplacement(
            wait.SessionId, wait.SessionStartedAt, wait.BlockedAt, wait.Id, session.Id, session.StartedAt,
            session.CapacityRecoveryActionKey);
    }

    private static bool IsStandingReplacement(
        Guid? waitSessionId, DateTime? waitStartedAt, DateTime blockedAt, Guid waitId, Guid sessionId,
        DateTime sessionStartedAt, string? sessionActionKey)
    {
        if (sessionStartedAt <= blockedAt)
            return false;
        if (waitSessionId is not null && waitStartedAt is not null)
            return sessionId != waitSessionId || sessionStartedAt != waitStartedAt;
        var prefix = $"{waitId:N}:";
        return sessionActionKey is null || !sessionActionKey.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static bool TryParseAgentKey(string consumerKey, out Guid agentId)
    {
        agentId = Guid.Empty;
        const string prefix = "agent:";
        return consumerKey.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParse(consumerKey[prefix.Length..], out agentId);
    }

    private static bool TryParseSessionKey(string consumerKey, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        const string prefix = "session:";
        return consumerKey.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParse(consumerKey[prefix.Length..], out sessionId);
    }

    private void LogQueueCleanup(int scanned, int detached, int deferred, int busy, long elapsedMs, long gateHoldMs) =>
        _logger.LogInformation(
            "Capacity obsolete queue scanned {Scanned} detached {Detached} deferred {Deferred} busy {Busy} elapsed {ElapsedMs} gateHold {GateHoldMs}",
            scanned, detached, deferred, busy, elapsedMs, gateHoldMs);

    private readonly record struct QueueCleanupCandidate(
        Guid WaitId,
        int Version,
        string ActionKey,
        AgentKind Kind,
        Guid MessageId,
        Guid SessionId,
        DateTime BlockedAt,
        string ConsumerKey);

    private readonly record struct StandingCleanupCandidate(
        Guid WaitId,
        int Version,
        string ActionKey,
        AgentKind Kind,
        Guid AgentId,
        Guid SessionId,
        DateTime BlockedAt,
        Guid? WaitSessionId,
        DateTime? WaitStartedAt);

    private enum CleanupOutcome
    {
        Detached,
        Deferred,
        Busy,
    }
}
