using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    internal const string AdmissionAlertSource = "dispatcher-admission";
    private const int AdmissionCommandTimeoutSeconds = 5;
    private const string ResumedRoutingQueueEventPrefix = "capacity returned: requeued on ";
    private const string QueuedStallAlertKind = "queued-stall";
    private static readonly TimeSpan AdmissionDiagnosticBudget = TimeSpan.FromSeconds(2);
    private readonly QueuedAdmissionAlertCursor _queuedAdmissionAlerts;

    private sealed class AdmissionPass
    {
        public int Eligible { get; set; }
        public int Examined { get; set; }
        public int Dispatched { get; set; }
        public int Failures { get; set; }
        public int StorageFailures { get; set; }
        public Dictionary<string, int> Skipped { get; } = new(StringComparer.Ordinal);

        public void Skip(string reason) => Skipped[reason] = Skipped.GetValueOrDefault(reason) + 1;
    }

    private AdmissionCandidate? _activeAdmissionCandidate;

    private sealed class AdmissionCandidate(IAdmissionTracking tracking, AgentTask task, CancellationToken shutdownToken)
    {
        // A rolled-back SaveChanges can already have accepted unrelated edits in the tracker's snapshot.
        // Keep the pre-candidate pending values so the next task's changes remain its own.
        public Guid? ClaimRevision { get; set; }
        public Guid ObservedRevision { get; } = task.ConcurrencyToken;
        public CancellationToken ShutdownToken { get; } = shutdownToken;
        public CapacityClaimReservation? Reservation { get; set; }
        public bool ClaimCommitted { get; set; }
        public bool LaunchAccepted { get; set; }
        public string? SkipReason { get; set; }

        public bool OwnsTracking(object entity) => tracking.OwnsTracking(entity);

        private bool _checkoutCommitted;

        public void CheckoutCommitted(Guid revision)
        {
            // Faults now belong to the recorded checkout's queued revision. Its save
            // also committed the pass's pending writes, which must not be replayed.
            ClaimRevision = revision;
            _checkoutCommitted = true;
        }

        public void ResetTracking() => tracking.Reset(_checkoutCommitted || ClaimCommitted);
    }

    private async Task<TickResult> RunAdmissionPassAsync(IReadOnlyList<Guid>? ready, CancellationToken ct)
    {
        var pass = new AdmissionPass();
        var started = _timeProvider.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.AdmissionPassBudgetSeconds), _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        var outcome = "completed";
        var commandTimeout = _store.CommandTimeout;
        try
        {
            if (commandTimeout is null or 0 or > AdmissionCommandTimeoutSeconds)
                _store.CommandTimeout = AdmissionCommandTimeoutSeconds;

            return await DispatchCoreAsync(ready, pass, ct, linked.Token);
        }
        catch (Exception) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            outcome = "budget-exhausted";
            return new TickResult(pass.Eligible, pass.Dispatched, 0, 0, pass.Failures,
                AdmissionBudgetExhausted: true, AdmissionStorageFailures: pass.StorageFailures);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "canceled";
            throw;
        }
        catch
        {
            outcome = "failed";
            throw;
        }
        finally
        {
            _store.CommandTimeout = commandTimeout;
            var skipped = string.Join(", ", pass.Skipped.Select(pair => $"{pair.Key}={pair.Value}"));
            var level = outcome is "budget-exhausted" or "failed" ? LogLevel.Warning
                : pass.Examined > 0 ? LogLevel.Information : LogLevel.Debug;
            _logger.Log(level,
                "Delegation admission {Pass} {Outcome}: examined={Examined}/{Eligible}, dispatched={Dispatched}, "
                + "failed={Failures}, skipped={Skipped}, elapsedMs={ElapsedMs}",
                ready is null ? "full" : "ready", outcome, pass.Examined, pass.Eligible, pass.Dispatched,
                pass.Failures, skipped, (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private bool IsAdmissionStorageFailure(Exception ex) => _store.IsAdmissionStorageFailure(ex);

    private async Task TryFailAdmissionCandidateAsync(
        AgentTask task, AdmissionCandidate candidate, Exception failure, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        var revision = candidate.ClaimCommitted ? task.ConcurrencyToken : candidate.ClaimRevision;
        if (revision is null)
            return;
        var status = candidate.ClaimCommitted ? AgentTaskStatus.Dispatched : AgentTaskStatus.Queued;
        var grokRules = failure is ConflictException { Code: GrokRulesArgvPolicy.ProblemCode } conflict
            ? conflict : null;
        var reason = grokRules?.Message ?? $"Dispatch failed before a session existed: {DispatchFailureDetail(failure)}";
        var code = failure is SpecialistIdentityMismatchException ? AgentTaskFailureCode.SpecialistIdentityMismatch
            : (AgentTaskFailureCode?)null;
        try
        {
            await using var scope = _scopeFactory?.CreateAsyncScope();
            var writer = scope?.ServiceProvider.GetRequiredService<AgentTaskDispatcher>() ?? this;
            await writer.FailAdmissionRevisionAsync(task.Id, revision.Value, status, reason, code, grokRules, token,
                candidate.Reservation);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not record dispatch failure for task {ShortId} ({ErrorType})",
                DelegationReportFormatter.Short(task.Id), ex.GetType().Name);
        }
    }

    private async Task FailAdmissionRevisionAsync(Guid taskId, Guid revision, AgentTaskStatus status,
        string reason, AgentTaskFailureCode? failureCode, ConflictException? grokRules, CancellationToken ct,
        CapacityClaimReservation? reservation = null)
    {
        var current = await _store.ReadAdmissionRevisionAsync(taskId, revision, status, ct);
        if (current is null)
            return;

        var now = UtcNow();
        var newRevision = Guid.NewGuid();
        var callerDebt = current.DispatchedAt is null && current.ReplyTo == AgentTaskReplyTo.Session
            && current.ParentSessionId is not null;
        AgentTaskLandNotification? notification;
        await using (var transaction = await _store.BeginAsync(ct))
        {
            // The conditional UPDATE owns the lock through the outbox commit.
            var updated = await _store.UpdateAdmissionRevisionFailedAsync(
                taskId, revision, status, newRevision, reason, failureCode, now, callerDebt, ct);
            if (updated == 0)
                return;
            if (updated != 1)
                throw new InvalidOperationException($"Dispatch failure matched {updated} task rows for {taskId:D}.");

            current.Status = AgentTaskStatus.Failed;
            current.ConcurrencyToken = newRevision;
            current.CompletedAt = now;
            current.FailureReason = reason;
            current.FailureCode = failureCode;
            if (grokRules is not null)
                await StageGrokRulesSessionFailureAsync(current, grokRules, ct);
            // A committed claim already has DispatchedAt set, so StageFailureAsync stores the
            // caller note only when this id is present. The pre-dispatch arm keeps the null id.
            Guid? deliveryFailureNotificationId = current.DispatchedAt is not null
                && current.ReplyTo == AgentTaskReplyTo.Session && current.ParentSessionId is not null
                ? Guid.NewGuid()
                : null;
            notification = await StageFailureAsync(current, reason, now, deliveryFailureNotificationId, null, null, ct);
            await _tasks.RemoveEphemeralAgentAsync(current, current.AgentId, ct);
            await _store.SaveAsync(ct);
            if (reservation is not null && _capacityRecovery is not null)
                await _capacityRecovery.ReleaseClaimReservationOnAsync(_store.Tasks.CapacityRecovery, taskId, current.AgentKind,
                    "claim-consume-failed", ct, reservation);
            await transaction.CommitAsync(ct);
        }
        await ReleaseFailedTaskAsync(current);
        await NotifyFailedTaskAsync(current, reason, grokRules is null ? "dispatch" : "grok-rules",
            notification, null, null, ct);
    }

    private async Task DetectQueuedAdmissionStallAsync(IReadOnlyList<AgentTask> queued, int localRemaining, CancellationToken ct)
    {
        if (!_settings.StallDetection.Enabled || _scopeFactory is null)
            return;
        var now = UtcNow();
        var cutoff = now.AddMinutes(-_settings.StallDetection.QueuedMinutes);
        var old = queued.Where(t => t.CreatedAt <= cutoff).Select(t => t.Id).ToArray();
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        try
        {
            if (_queuedAdmissionAlerts.PruneDue())
                await PruneClosedQueuedAlertMarkersAsync(token);
            if (old.Length == 0)
                return;

            var candidates = await _store.ListStallCandidatesAsync(old, now, token);
            if (candidates.Count == 0)
                return;

            var start = _queuedAdmissionAlerts.NextStart(candidates);
            foreach (var task in candidates.Skip(start).Concat(candidates.Take(start)))
            {
                token.ThrowIfCancellationRequested();
                // Advance before the probe because it can spend the rest of the budget.
                _queuedAdmissionAlerts.RecordAttempt(task);
                if (!await HasFreeAdmissionCapacityAsync(task.RunnerId, task.Id, localRemaining, token))
                    continue;
                if (await ClassifyRequiredPlatformAsync(task, token) is not null)
                    continue;

                var entry = await _store.LatestAdmissionQueueEventAsync(task.Id, ResumedRoutingQueueEventPrefix, token);
                var queuedAt = entry?.At ?? task.CreatedAt;
                if (queuedAt > cutoff)
                    continue;

                var key = $"{AdmissionAlertSource}:queued:{task.Id:D}:{task.Attempt}:{queuedAt.Ticks}";
                _queuedAdmissionAlerts.RequestPrune();
                await RaiseAdmissionAlertAsync(new AlertRaise(AlertSeverity.Warning, AdmissionAlertSource,
                    "Delegation task queued with free capacity",
                    $"Task {task.Id:D} (attempt {task.Attempt}) has been queued since {queuedAt:O}. "
                    + $"Host '{task.RunnerId ?? "local"}' has admission capacity.", key), Guid.NewGuid(), token,
                    new AdmissionQueueEntry(task.Id, task.ConcurrencyToken, QueuedStallAlertKind, entry?.Id ?? task.Id,
                        queuedAt, task.Attempt));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not check queued admission stalls ({ErrorType})", ex.GetType().Name);
        }
    }

    // A closing task may re-enter the queue while another scope is pruning its old marker.
    // Capture its entry identity before locking, then skip locked or replaced markers.
    private Task PruneClosedQueuedAlertMarkersAsync(CancellationToken ct) =>
        _store.PruneClosedQueuedAlertMarkersAsync(QueuedStallAlertKind, ResumedRoutingQueueEventPrefix, ct);

    private async Task<bool> HasFreeAdmissionCapacityAsync(string? runnerId, Guid taskId, int localRemaining, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId))
            return localRemaining > 0;
        if (_runners is null)
            return false;

        try { _runners.ResolveForNewWork(runnerId); }
        catch (Exception ex) when (ex is ServiceUnavailableException or ConflictException) { return false; }

        var capacity = _hostLimits.GetValueOrDefault(runnerId)?.Effective ?? _runners.DeclaredCapacity(runnerId);
        return capacity is int seats && (await ReadRunnerOccupancyAsync(runnerId, taskId, ct)).Occupied < seats;
    }

    internal async Task<bool> RaiseAdmissionAlertAsync(
        AlertRaise alert, Guid alertId, CancellationToken ct, AdmissionQueueEntry? queueEntry = null)
    {
        if (_scopeFactory is null)
            return false;
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IAlertService>() is AlertService alerts)
                return await alerts.TryRaiseAdmissionAsync(alert, alertId, queueEntry, linked.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not raise admission alert {Title} ({ErrorType})", alert.Title, ex.GetType().Name);
        }
        return false;
    }
}

/// <summary>Schedules aged alert scans and marker cleanup across scoped dispatcher instances.</summary>
public sealed class QueuedAdmissionAlertCursor
{
    private const int PruneIntervalPasses = 12;
    private readonly object _cursorGate = new();
    private (DateTime CreatedAt, Guid Id)? _lastAttempt;
    private int _prunePass;
    private int _pruneRequested;

    internal int NextStart(List<AgentTask> candidates)
    {
        lock (_cursorGate)
        {
            if (_lastAttempt is not { } last)
                return 0;
            var next = candidates.FindIndex(t => t.CreatedAt > last.CreatedAt
                || (t.CreatedAt == last.CreatedAt && t.Id.CompareTo(last.Id) > 0));
            return Math.Max(next, 0);
        }
    }

    internal void RecordAttempt(AgentTask task)
    {
        lock (_cursorGate)
            _lastAttempt = (task.CreatedAt, task.Id);
    }

    internal void RequestPrune() => Interlocked.Exchange(ref _pruneRequested, 1);

    // Check promptly after a marker write. The periodic check also reclaims rows
    // left by other replicas or a previous process without querying on every idle tick.
    internal bool PruneDue()
    {
        var periodic = Interlocked.Increment(ref _prunePass) % PruneIntervalPasses == 0;
        return Interlocked.Exchange(ref _pruneRequested, 0) != 0 || periodic;
    }
}
