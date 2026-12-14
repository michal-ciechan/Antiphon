using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    internal const int AdmissionDatabaseAttemptLimit = 3;
    private const int AdmissionDatabaseBackoffSeconds = 5;

    private static PostgresException? AdmissionPostgresFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is PostgresException postgres)
                return postgres;
        return null;
    }

    private static bool IsTransientAdmissionFailure(Exception ex)
    {
        if (AdmissionPostgresFailure(ex) is { } pg)
            return pg.SqlState is "55P03" or "40P01" or "40001" or "57014" or "57P01" or "57P02" or "57P03"
                or "53300" or "53400"
                || pg.SqlState.StartsWith("08", StringComparison.Ordinal);
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is TimeoutException || current is NpgsqlException { IsTransient: true })
                return true;
        return false;
    }

    private async Task RecordAdmissionStorageFailureAsync(AgentTask task, AdmissionCandidate candidate,
        Exception failure, CancellationToken ct)
    {
        var revision = candidate.ClaimRevision ?? candidate.ObservedRevision;
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        try
        {
            await using var scope = _scopeFactory?.CreateAsyncScope();
            var writer = scope?.ServiceProvider.GetRequiredService<AgentTaskDispatcher>() ?? this;
            await writer.RecordQueuedDatabaseFaultAsync(task, revision, candidate.Reservation, failure, token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not record admission database fault for task {ShortId} ({ErrorType})",
                DelegationReportFormatter.Short(task.Id), ex.GetType().Name);
        }
    }

    private async Task RecordQueuedDatabaseFaultAsync(AgentTask task, Guid revision,
        CapacityClaimReservation? reservation, Exception failure, CancellationToken ct)
    {
        var transient = IsTransientAdmissionFailure(failure);
        var reason = $"Dispatch failed before a session existed: {DispatchFailureDetail(failure)}";
        var exhausted = $"Dispatch database retry limit reached after {AdmissionDatabaseAttemptLimit} attempts: "
            + DispatchFailureDetail(failure);
        var now = UtcNow();
        var next = now.AddSeconds(AdmissionDatabaseBackoffSeconds);
        var attempts = transient ? 1 : 0;
        var terminal = transient ? null : reason;
        // The receipt upsert keyed by (task, revision); the store explains why only a due failure spends an attempt.
        await _partials.UpsertAdmissionRetryAsync(task.Id, revision, attempts, now, next, terminal,
            reservation?.WaitId, reservation?.ActionKey, reservation?.GrantVersion, transient, reason, exhausted,
            AdmissionDatabaseBackoffSeconds, AdmissionDatabaseAttemptLimit, ct);

        var stored = await _partials.AdmissionRetryAsync(task.Id, revision, ct);
        if (stored?.TerminalReason is not null)
        {
            await SettleAdmissionDatabaseFaultAsync(task.Id, stored, ct);
            return;
        }

        if (reservation is not null && AdmissionPostgresFailure(failure) is { } postgres
            && postgres.SqlState is "40P01" or "40001")
        {
            await using var tx = await _partials.BeginTransactionAsync(ct);
            if (await _partials.IsQueuedRevisionUnlockedAsync(task.Id, revision, ct))
                await WarnCapacityConsumeRefusedAsync(task, postgres.SqlState, ct);
            await tx.CommitAsync(ct);
        }
    }

    // The main dispatcher file's commit-fault diagnostics take the same lock on the same context.
    private Task<bool> IsQueuedRevisionUnlockedAsync(Guid taskId, Guid revision, CancellationToken ct) =>
        _partials.IsQueuedRevisionUnlockedAsync(taskId, revision, ct);

    private async Task SettleAdmissionDatabaseFaultAsync(Guid taskId, AgentTaskAdmissionRetry fault, CancellationToken ct)
    {
        var reservation = fault is { WaitId: Guid wait, ActionKey: string action, GrantVersion: int generation }
            ? new CapacityClaimReservation(wait, action, generation) : (CapacityClaimReservation?)null;
        await FailAdmissionRevisionAsync(taskId, fault.Revision, AgentTaskStatus.Queued,
            fault.TerminalReason!, null, null, ct, reservation);
    }

    private async Task RetryAdmissionFailureWriteAsync(AgentTask task, AgentTaskAdmissionRetry fault, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await using var scope = _scopeFactory?.CreateAsyncScope();
            var writer = scope?.ServiceProvider.GetRequiredService<AgentTaskDispatcher>() ?? this;
            await writer.SettleAdmissionDatabaseFaultAsync(task.Id, fault, linked.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not settle admission database fault for task {ShortId} ({ErrorType})",
                DelegationReportFormatter.Short(task.Id), ex.GetType().Name);
        }
    }
}
