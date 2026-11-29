using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    internal const string AdmissionAlertSource = "dispatcher-admission";
    private const int AdmissionCommandTimeoutSeconds = 5;
    private static readonly TimeSpan AdmissionDiagnosticBudget = TimeSpan.FromSeconds(2);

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

    private sealed class AdmissionCandidate
    {
        public Guid? ClaimRevision { get; set; }
        public bool ClaimCommitted { get; set; }
        public string? SkipReason { get; set; }
    }

    private async Task<TickResult> RunAdmissionPassAsync(IReadOnlyList<Guid>? ready, CancellationToken ct)
    {
        var pass = new AdmissionPass();
        var started = _timeProvider.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_settings.AdmissionPassBudgetSeconds), _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        var outcome = "completed";
        var commandTimeout = _db.Database.GetCommandTimeout();
        try
        {
            if (commandTimeout is null or 0 or > AdmissionCommandTimeoutSeconds)
                _db.Database.SetCommandTimeout(AdmissionCommandTimeoutSeconds);

            return await DispatchCoreAsync(ready, pass, linked.Token);
        }
        catch (Exception) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            outcome = "budget-exhausted";
            _db.ChangeTracker.Clear();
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
            _db.Database.SetCommandTimeout(commandTimeout);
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

    private static bool IsAdmissionStorageFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is NpgsqlException or DbUpdateException or TimeoutException)
                return true;
        return false;
    }

    private async Task TryFailAdmissionCandidateAsync(
        AgentTask task, AdmissionCandidate candidate, Exception failure, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        // A rollback can leave pending inserts and stale revisions in EF. Re-read only this
        // revision and acquire it without waiting; a concurrent owner gets to finish its work.
        var revision = candidate.ClaimCommitted ? task.ConcurrencyToken : candidate.ClaimRevision;
        var status = candidate.ClaimCommitted ? AgentTaskStatus.Dispatched : AgentTaskStatus.Queued;
        try
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(token);
            var current = await _db.AgentTasks.FromSqlInterpolated(
                $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE SKIP LOCKED")
                .FirstOrDefaultAsync(t => t.Status == status && t.ConcurrencyToken == revision, token);
            if (current is null)
                return;

            if (failure is ConflictException conflict && conflict.Code == GrokRulesArgvPolicy.ProblemCode)
                await FailClaimedGrokRulesDispatchAsync(current, conflict, token, transaction.CommitAsync);
            else
                await FailAndNotifyAsync(current,
                    $"Dispatch failed before a session existed: {DispatchFailureDetail(failure)}",
                    "dispatch", token,
                    failure is SpecialistIdentityMismatchException ? AgentTaskFailureCode.SpecialistIdentityMismatch : null,
                    commitBeforeNotify: transaction.CommitAsync);
            await TerminalTaskResidue.RetireAsync(current, _db, _queue, _leaseWaiters, _logger, token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not record dispatch failure for task {ShortId} ({ErrorType})",
                DelegationReportFormatter.Short(task.Id), ex.GetType().Name);
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    private async Task DetectQueuedAdmissionStallAsync(IReadOnlyList<AgentTask> queued, int localRemaining, CancellationToken ct)
    {
        if (!_settings.StallDetection.Enabled || _scopeFactory is null)
            return;
        var now = UtcNow();
        var cutoff = now.AddMinutes(-_settings.StallDetection.QueuedMinutes);
        var old = queued.Where(t => t.CreatedAt <= cutoff).Select(t => t.Id).ToArray();
        if (old.Length == 0)
            return;

        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        try
        {
            var candidates = await _db.AgentTasks.AsNoTracking()
                .Where(t => old.Contains(t.Id) && t.Status == AgentTaskStatus.Queued
                    && (t.DispatchNotBeforeAt == null || t.DispatchNotBeforeAt <= now))
                .Select(t => new { t.Id, t.Attempt, t.RunnerId, t.CreatedAt })
                .ToListAsync(token);
            foreach (var task in candidates)
            {
                if (!await HasFreeAdmissionCapacityAsync(task.RunnerId, task.Id, localRemaining, token))
                    continue;

                var queuedAt = task.Attempt == 1 ? task.CreatedAt
                    : await _db.AgentTaskEvents.Where(e => e.AgentTaskId == task.Id
                            && (e.Type == AgentTaskEventType.Retried || e.Type == AgentTaskEventType.Replied
                                || e.Type == AgentTaskEventType.Escalated))
                        .MaxAsync(e => (DateTime?)e.At, token) ?? task.CreatedAt;
                if (queuedAt > cutoff)
                    continue;

                var key = $"{AdmissionAlertSource}:queued:{task.Id:D}:{task.Attempt}";
                if (await _db.Alerts.AsNoTracking().AnyAsync(a => a.DedupKey == key, token))
                    continue;

                await RaiseAdmissionAlertAsync(new AlertRaise(AlertSeverity.Warning, AdmissionAlertSource,
                    "Delegation task queued with free capacity",
                    $"Task {task.Id:D} (attempt {task.Attempt}) has been queued since {queuedAt:O}. "
                    + $"Host '{task.RunnerId ?? "local"}' has admission capacity.", key), token);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not check queued admission stalls ({ErrorType})", ex.GetType().Name);
        }
    }

    private async Task<bool> HasFreeAdmissionCapacityAsync(string? runnerId, Guid taskId, int localRemaining, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(runnerId) || RunnerRequestIntent.IsDesktopAlias(runnerId))
            return localRemaining > 0;
        if (_runners is null)
            return false;

        try { _runners.ResolveForNewWork(runnerId); }
        catch (Exception ex) when (ex is ServiceUnavailableException or ConflictException) { return false; }

        var capacity = _hostLimits.GetValueOrDefault(runnerId)?.Effective ?? _runners.DeclaredCapacity(runnerId);
        return capacity is int seats && await CountRunnerOccupancyAsync(runnerId, taskId, ct) < seats;
    }

    internal async Task RaiseAdmissionAlertAsync(AlertRaise alert, CancellationToken ct)
    {
        if (_scopeFactory is null)
            return;
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IAlertService>() is { } alerts)
                await alerts.RaiseAsync(alert, linked.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not raise admission alert {Title} ({ErrorType})", alert.Title, ex.GetType().Name);
        }
    }
}
