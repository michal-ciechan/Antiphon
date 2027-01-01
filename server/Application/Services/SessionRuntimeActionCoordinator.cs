using Antiphon.Server.Application.Core;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Bounded execution hints backed by transactional transcript action debt.</summary>
public sealed class SessionRuntimeActionCoordinator(
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<SessionRuntimeActionCoordinator> logger)
{
    internal const int WorkerCount = 4;
    internal const int HintCapacity = 128;
    internal const int PageSize = 128;
    internal const int QueuePhase = 8;
    internal const int ChannelReplyPhase = 4;
    // A channel reply that failed, or that waits behind one, is its own debt row so
    // a channel outage cannot hold settlement, refinement confirmation or catch-up.
    internal const string ChannelReplyDebt = "channel";
    private const string DeferredReason = "Deferred";
    private const int RetryLogCapacity = 1024;
    private static readonly TimeSpan RetryLogInterval = TimeSpan.FromMinutes(10);
    private readonly Channel<Guid> _hints = Channel.CreateBounded<Guid>(new BoundedChannelOptions(HintCapacity)
        { FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
    // Contains active execution owners only, at most WorkerCount. Overflow lives in PostgreSQL.
    private readonly ConcurrentDictionary<Guid, byte> _owners = new();
    private readonly Channel<bool> _scan = Channel.CreateBounded<bool>(1);
    private readonly ConcurrentDictionary<Guid, DateTime> _retryInformationAt = new();
    private readonly object _retryLogGate = new();
    private int _running;

    internal bool Hint(Guid sessionId)
    {
        if (_hints.Writer.TryWrite(sessionId)) return true;
        _scan.Writer.TryWrite(true);
        try { logger.LogWarning("Action hints saturated for session {SessionId}; capacity {HintCapacity}, owners {OwnerCount}", sessionId, HintCapacity, _owners.Count); }
        catch { }
        return false;
    }

    internal static SessionRuntimeAction Admit(ISessionRuntimeActionStore store, TranscriptEntry row,
        SessionRunnerTranscriptEvent source, DateTime generation, bool boundary, DateTime now,
        Guid? taskId = null, int? taskAttempt = null) =>
        Admit(store.Add, row, source, generation, boundary, now, taskId, taskAttempt);

    internal static SessionRuntimeAction Admit(Action<SessionRuntimeAction> add, TranscriptEntry row,
        SessionRunnerTranscriptEvent source, DateTime generation, bool boundary, DateTime now,
        Guid? taskId = null, int? taskAttempt = null)
    {
        var action = new SessionRuntimeAction { Id = Guid.NewGuid(), AgentSessionId = row.AgentSessionId,
            TranscriptEntryId = row.Id, AcceptedGeneration = generation, Sequence = row.Sequence,
            AcceptedTaskId = taskId, AcceptedTaskAttempt = taskAttempt,
            ProducerSequence = source.Sequence, TurnBoundary = boundary, CreatedAt = now, DueAt = now,
            ManualCompactBoundary = TranscriptKinds.IsManualCompactBoundary(source.Kind, source.Text),
            UiProjectionDelta = TranscriptUiProjection.Capture(source, row) };
        add(action);
        return action;
    }

    internal async Task RequestAsync(Guid sessionId, string kind, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var state = scope.ServiceProvider.GetRequiredService<SessionStateStore>();
        using var lease = await state.BeginWriteAsync(sessionId, ct);
        var store = scope.ServiceProvider.GetRequiredService<ISessionRuntimeActionStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var generation = await store.GenerationAsync(sessionId, ct);
        if (generation is null) return;
        var sequence = await store.LatestSequenceAsync(sessionId, ct) ?? 0;
        var action = await store.FindAsync(sessionId, sequence, kind, ct);
        if (action is null)
        {
            var task = await store.FindActiveTaskAsync(sessionId, ct);
            store.Add(new SessionRuntimeAction { Id = Guid.NewGuid(), AgentSessionId = sessionId,
                AcceptedGeneration = generation, Sequence = sequence, TriggerKind = kind,
                AcceptedTaskId = task?.Id, AcceptedTaskAttempt = task?.Attempt,
                Phase = kind == "status" ? QueuePhase : 1, CreatedAt = clock.GetUtcNow().UtcDateTime,
                DueAt = clock.GetUtcNow().UtcDateTime });
        }
        else action.DueAt = clock.GetUtcNow().UtcDateTime;
        await unitOfWork.SaveAsync(ct);
        Hint(sessionId);
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("Action workers already running.");
        try
        {
            await Task.WhenAll(Enumerable.Range(0, WorkerCount).Select(_ => WorkAsync(ct)).Append(DiscoverAsync(ct)));
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        using var backstop = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        Task<bool>? tick = null;
        Task<bool>? overflow = null;
        Guid? cursor = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(SessionRuntimeActionCoordinator));
                var store = scope.ServiceProvider.GetRequiredService<ISessionRuntimeActionStore>();
                var now = clock.GetUtcNow().UtcDateTime;
                var sessions = await store.ReadDueSessionsAsync(now, cursor, PageSize, ct);
                // Discovery may wait for capacity; ingestion only offers nonblocking hints.
                // Retaining this bounded page avoids losing overflow IDs on a frozen clock.
                foreach (var sessionId in sessions) await _hints.Writer.WriteAsync(sessionId, ct);
                cursor = sessions.Count == PageSize ? sessions[^1] : null;
                if (cursor is not null) continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { Diagnostic(ex, "Action discovery failed", Guid.Empty); }
            // Retain the pending wait across scans. A timer tick and an overflow signal are both
            // normal wakeups, and canceling and awaiting the loser throws on every idle scan.
            tick ??= backstop.WaitForNextTickAsync(ct).AsTask();
            overflow ??= _scan.Reader.ReadAsync(ct).AsTask();
            await Task.WhenAny(tick, overflow);
            if (tick.IsCompleted) tick = null;
            if (overflow.IsCompleted) overflow = null;
        }
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var sessionId in _hints.Reader.ReadAllAsync(ct))
            {
                if (!_owners.TryAdd(sessionId, 0)) continue;
                var more = false;
                try { more = await DrainPageAsync(sessionId, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { Diagnostic(ex, "Action session execution failed", sessionId); }
                finally { _owners.TryRemove(sessionId, out _); }
                // Offer the continuation only after releasing ownership. Otherwise a free
                // worker can consume and discard this session's sole second-page hint.
                if (more) Hint(sessionId);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task<bool> DrainPageAsync(Guid sessionId, CancellationToken ct)
    {
        await ObserveDebtAsync(sessionId, "start", ct);
        try { return await DrainCoreAsync(sessionId, ct); }
        finally { await ObserveDebtAsync(sessionId, "end", CancellationToken.None); }
    }

    private async Task<bool> DrainCoreAsync(Guid sessionId, CancellationToken ct)
    {
        for (var i = 0; i < PageSize; i++)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionRuntimeActionStore>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            // Route all committed work before considering any idle request. A failed earlier
            // action holds this session's order, without occupying a worker between retries.
            // Channel debt holds only later channel debt to the same destination (CARD-1434): the
            // earliest due row per conversation key runs; a null key is every destination.
            // Late-confirmed sources count too, even when the carried key is a different chat
            // (CARD-1826).
            var now = clock.GetUtcNow().UtcDateTime;
            var action = await store.ReadHeadAsync(sessionId, now, QueuePhase, ChannelReplyDebt, ct);
            if (action is null) return false;
            // A queue wakeup is coalescible only after all of its routing has completed.
            // New work must be able to replace a deferred wakeup before its retry is due.
            var newerQueueRequest = action.Phase == QueuePhase && action.FailureReason == DeferredReason
                && await store.HasNewerQueueRequestAsync(sessionId, action, QueuePhase, ct);
            var superseded = newerQueueRequest
                && (action.TurnBoundary || action.ManualCompactBoundary || action.TriggerKind == "status");
            // A typed handoff must execute its own queue phase, never transfer its identity
            // to a wakeup. The same newer-request ordering can still make it eligible early.
            var recheckHandoff = newerQueueRequest && action.TranscriptEntryId is null
                && action.TriggerKind.StartsWith("review:", StringComparison.Ordinal);
            if (action.DueAt > clock.GetUtcNow().UtcDateTime && !superseded && !recheckHandoff) return false;
            ObserveAction(action);
            try
            {
                if (await ExecuteAsync(scope.ServiceProvider, store, unitOfWork, action, superseded, ct) == ExecutionDisposition.Deferred)
                    return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                unitOfWork.Discard();
                var attempts = Math.Min(action.Attempts + 1, 31);
                var due = RetryAt(attempts);
                var reason = ex.GetType().Name;
                await store.RecordFailureAsync(action.Id, attempts, due, reason, ct);
                Diagnostic(ex, "Action phase retained for retry", sessionId);
                if (action.TriggerKind != ChannelReplyDebt) return false;
                // Later replies to a destination this row still owes wait for this one; they need
                // no wakeup before it is due. Same destination predicate as head selection.
                await store.DeferLaterRepliesAsync(sessionId, action, ChannelReplyDebt, due, ct);
            }
        }
        return true;
    }

    internal static SessionRunnerTranscriptEvent RestoreTranscriptPayload(TranscriptEntry row, SessionRuntimeAction action) =>
        TranscriptUiProjection.Restore(row, action);

    private DateTime RetryAt(int attempts) => clock.GetUtcNow().UtcDateTime
        .AddSeconds(Math.Min(30, 1 << Math.Min(attempts - 1, 5)));

    private enum ExecutionDisposition { Continue, Deferred }

    private async Task<ExecutionDisposition> ExecuteAsync(IServiceProvider services, ISessionRuntimeActionStore store,
        IUnitOfWork unitOfWork, SessionRuntimeAction action, bool superseded, CancellationToken ct)
    {
        var row = action.TranscriptEntryId is { } id
            ? await store.ReadTranscriptAsync(id, ct) : null;
        var runtime = services.GetRequiredService<AgentSessionRuntime>();
        if (action.TriggerKind == ChannelReplyDebt)
        {
            // CARD-1434: a reply that has failed to the give-up bound is abandoned with a
            // Critical ChannelReplyLost (PublishFailed) and its row removed, so later replies
            // to that destination flow instead of waiting for the TTL's misreport.
            var exhausted = await runtime.TryAbandonExhaustedChannelDebtAsync(action.AgentSessionId, action.Sequence,
                action.LateConfirmedChannelMessageIds,
                new ChannelReplyDebtState(action.Attempts, action.CreatedAt, action.FailureReason), ct);
            if (!exhausted)
            {
                await runtime.ExecuteActionChannelReplyAsync(action.AgentSessionId, action.Sequence, ct,
                    action.ConversationKey);
                // CARD-1433: a debt row that carries late-confirmed sources publishes them too.
                if (action.LateConfirmedChannelMessageIds.Length > 0)
                    await runtime.ExecuteActionLateConfirmAsync(action, ct);
            }
            store.Remove(action);
            await unitOfWork.SaveAsync(ct);
            return ExecutionDisposition.Continue;
        }
        var routed = action.Phase < QueuePhase;
        while (action.Phase < QueuePhase)
        {
            ct.ThrowIfCancellationRequested();
            if (action.Phase == ChannelReplyPhase && AgentSessionRuntime.RoutesReplies(action, row))
                await ExecuteChannelReplyPhaseAsync(runtime, store, action, ct);
            else await runtime.ExecuteActionPhaseAsync(action, row, ct);
            // One save per phase that does something. The stored phase is always the next one with work, so a
            // restart resumes exactly there.
            do action.Phase++;
            while (action.Phase < QueuePhase && !AgentSessionRuntime.PhaseHasWork(action, row));
            action.Attempts = 0;
            action.FailureReason = null;
            await unitOfWork.SaveAsync(ct);
        }
        if (row is not null && !action.TurnBoundary
            && !action.ManualCompactBoundary
            || action.TriggerKind == "catchup")
        {
            store.Remove(action);
            await unitOfWork.SaveAsync(ct);
            return ExecutionDisposition.Continue;
        }
        // Re-select after routing so an older deferred queue wakeup can observe this
        // replacement before the new request completes and disappears.
        if (routed) return ExecutionDisposition.Continue;
        // Re-query after routing: ingestion may have advanced while a downstream awaited.
        // Channel debt is not routing the queue waits for; the dispatcher resolves its
        // turn from stored rows, and replies keep their own order.
        if (await store.HasPendingRoutingAsync(action, QueuePhase, ChannelReplyDebt, ct))
            return ExecutionDisposition.Continue;
        var generation = await store.GenerationAsync(action.AgentSessionId, ct);
        if (generation == action.AcceptedGeneration && action.Phase == QueuePhase)
        {
            var result = await runtime.ExecuteActionQueueAsync(action, superseded, ct);
            // The queue saves exact source IDs alongside the receipt verdict. Do not erase
            // that obligation with this context's older copy when acknowledging the phase.
            await store.ReloadAsync(action, ct);
            if (result.Deferred)
            {
                action.Attempts = Math.Min(action.Attempts + 1, 31);
                action.DueAt = RetryAt(action.Attempts);
                action.FailureReason = DeferredReason;
                await unitOfWork.SaveAsync(ct);
                // The newer wake remains behind this head. Yield after one failed recheck
                // so it cannot bypass the freshly persisted retry for the whole page.
                return ExecutionDisposition.Deferred;
            }
            action.LateConfirmedChannelMessageIds = action.LateConfirmedChannelMessageIds
                .Union(result.LateConfirmedChannelMessageIds).ToArray();
            action.Phase++;
            action.Attempts = 0;
            action.FailureReason = null;
            await unitOfWork.SaveAsync(ct);
        }
        if (action.Phase > QueuePhase)
            await ExecuteLateConfirmPhaseAsync(runtime, store, action, ct);
        store.Remove(action);
        await unitOfWork.SaveAsync(ct);
        return ExecutionDisposition.Continue;
    }

    /// <summary>
    /// Runs this action's channel reply, unless an earlier reply to the same destination is
    /// still owed. A failed or waiting reply becomes channel debt keyed by its destination,
    /// saved with this action's phase advance, so the later phases (review, settlement,
    /// refinement confirmation, catch-up) still run. A trigger with no publishable boundary
    /// publishes nothing and owes nothing (CARD-1434 D-2).
    /// </summary>
    private async Task ExecuteChannelReplyPhaseAsync(AgentSessionRuntime runtime, ISessionRuntimeActionStore store,
        SessionRuntimeAction action, CancellationToken ct)
    {
        // Everything the dispatcher does for this phase, route resolution included, sits inside
        // one failure envelope: a throw anywhere here becomes debt (the CARD-1422 rule), never a
        // retained action that holds the turn's later phases. A resolver failure leaves the key
        // null, so the debt waits for and holds every destination until it runs.
        string? key = null;
        DateTime? owed = null;
        Exception? failure = null;
        try
        {
            var route = await runtime.ResolveActionChannelRouteAsync(action.AgentSessionId, action.Sequence, ct);
            key = route?.ConversationKey;
            if (route is not null)
                owed = await store.ReadEarlierReplyDueAsync(action, key, ChannelReplyDebt, ct);
            if (owed is null)
            {
                // No route: nothing publishes from this trigger, so a completed dispatch owes nothing.
                await runtime.ExecuteActionChannelReplyAsync(action.AgentSessionId, action.Sequence, ct, key);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { failure = ex; }
        var now = clock.GetUtcNow().UtcDateTime;
        if (await store.HasReplyDebtAsync(action, ChannelReplyDebt, ct)) return;
        store.Add(new SessionRuntimeAction { Id = Guid.NewGuid(),
            AgentSessionId = action.AgentSessionId, AcceptedGeneration = action.AcceptedGeneration,
            AcceptedTaskId = action.AcceptedTaskId, AcceptedTaskAttempt = action.AcceptedTaskAttempt,
            Sequence = action.Sequence, ProducerSequence = action.ProducerSequence,
            TriggerKind = ChannelReplyDebt, Phase = ChannelReplyPhase, CreatedAt = now,
            DueAt = failure is null ? (owed > now ? owed.Value : now) : RetryAt(1),
            Attempts = failure is null ? 0 : 1, FailureReason = failure?.GetType().Name,
            ConversationKey = key });
        if (failure is not null) Diagnostic(failure, "Channel reply retained as debt", action.AgentSessionId);
    }

    /// <summary>
    /// CARD-1433: publishes this action's late-confirmed channel sources, unless an earlier
    /// reply to their destination is still owed at or below this sequence. A waiting or failed
    /// publication becomes channel debt at this sequence carrying the source ids (merged into
    /// the phase-4 row when one exists), saved with the action's removal, so later queue
    /// actions are not held behind it. Late-confirmed replies still publish after any earlier
    /// owed reply to the same destination, never past it.
    /// </summary>
    private async Task ExecuteLateConfirmPhaseAsync(AgentSessionRuntime runtime, ISessionRuntimeActionStore store,
        SessionRuntimeAction action, CancellationToken ct)
    {
        var ids = action.LateConfirmedChannelMessageIds;
        if (ids.Length == 0) return;
        var keys = await store.ReadConversationKeysAsync(action.AgentSessionId, ids, ct);
        var key = keys.Count == 1 ? keys[0] : null;
        var owed = await store.ReadLateReplyDueAsync(action, key, ChannelReplyDebt, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        Exception? failure = null;
        if (owed is null)
        {
            try
            {
                await runtime.ExecuteActionLateConfirmAsync(action, ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { failure = ex; }
        }
        var debt = await store.FindAsync(action.AgentSessionId, action.Sequence, ChannelReplyDebt, ct);
        if (debt is not null)
        {
            debt.LateConfirmedChannelMessageIds = debt.LateConfirmedChannelMessageIds.Union(ids).ToArray();
            // CARD-1826: a carried key is the chat this row publishes to. Late sources for
            // another chat must not clear it; head selection still waits for their chats.
        }
        else
            store.Add(new SessionRuntimeAction { Id = Guid.NewGuid(),
                AgentSessionId = action.AgentSessionId, AcceptedGeneration = action.AcceptedGeneration,
                AcceptedTaskId = action.AcceptedTaskId, AcceptedTaskAttempt = action.AcceptedTaskAttempt,
                Sequence = action.Sequence, ProducerSequence = action.ProducerSequence,
                TriggerKind = ChannelReplyDebt, Phase = ChannelReplyPhase, CreatedAt = now,
                DueAt = failure is null ? (owed > now ? owed.Value : now) : RetryAt(1),
                Attempts = failure is null ? 0 : 1, FailureReason = failure?.GetType().Name,
                ConversationKey = key, LateConfirmedChannelMessageIds = ids });
        if (failure is not null) Diagnostic(failure, "Late-confirm publication retained as debt", action.AgentSessionId);
    }

    private void Diagnostic(Exception exception, string message, Guid sessionId)
    {
        try { logger.LogWarning("{ActionMessage} for session {SessionId}; failure {FailureType}", message, sessionId, exception.GetType().Name); }
        catch { /* Diagnostics cannot change admission or ownership. */ }
    }

    private async Task ObserveDebtAsync(Guid sessionId, string transition, CancellationToken ct)
    {
        if (!logger.IsEnabled(LogLevel.Debug)) return;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionRuntimeActionStore>();
            var debt = await store.ReadDebtAsync(sessionId, ct);
            logger.LogDebug("Action worker {Transition} session {SessionId}; pending {PendingCount}, frontier {Frontier}",
                transition, sessionId, debt?.Count ?? 0, debt?.Frontier ?? 0L);
        }
        catch { /* Observability has no completion authority. */ }
    }

    private void ObserveAction(SessionRuntimeAction action)
    {
        try
        {
            var level = action.Attempts > 0 && DueForRetryInformation(action.Id)
                ? LogLevel.Information
                : LogLevel.Debug;
            logger.Log(level, "Action {ActionId} session {SessionId}; phase {Phase}, age {AgeSeconds}s, frontier {Frontier}, attempts {Attempts}",
                action.Id, action.AgentSessionId, action.Phase, Math.Max(0, (clock.GetUtcNow().UtcDateTime - action.CreatedAt).TotalSeconds),
                action.Sequence, action.Attempts);
        }
        catch { }
    }

    private bool DueForRetryInformation(Guid actionId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_retryLogGate)
        {
            if (_retryInformationAt.TryGetValue(actionId, out var last) && now - last < RetryLogInterval)
                return false;
            if (!_retryInformationAt.ContainsKey(actionId) && _retryInformationAt.Count >= RetryLogCapacity)
                _retryInformationAt.Clear();
            _retryInformationAt[actionId] = now;
            return true;
        }
    }
}
