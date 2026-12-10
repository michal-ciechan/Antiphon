using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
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
        // MVCC can read the task's old revision even while a different transaction holds its row
        // lock. The receipt has its own key and no FK to that row. Only a due failure spends an
        // attempt, including when two replicas saw the same queued snapshot before either failed.
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTaskAdmissionRetries" AS retry
                ("TaskId", "Revision", "Attempts", "FirstFaultAt", "NextAttemptAt", "TerminalReason",
                 "WaitId", "ActionKey", "GrantVersion")
            SELECT "Id", "ConcurrencyToken", {attempts}, {now}, {next}, {terminal},
                {reservation?.WaitId}, {reservation?.ActionKey}, {reservation?.GrantVersion}
            FROM "AgentTasks"
            WHERE "Id" = {task.Id} AND "ConcurrencyToken" = {revision}
                AND "Status" = {(int)AgentTaskStatus.Queued}
            ON CONFLICT ("TaskId", "Revision") DO UPDATE SET
                "Attempts" = retry."Attempts" + EXCLUDED."Attempts",
                "NextAttemptAt" = {now} + make_interval(secs => {AdmissionDatabaseBackoffSeconds} * (retry."Attempts" + 1)),
                "TerminalReason" = CASE
                    WHEN NOT {transient} THEN {reason}
                    WHEN retry."Attempts" + 1 >= {AdmissionDatabaseAttemptLimit} THEN {exhausted}
                END,
                "WaitId" = COALESCE(EXCLUDED."WaitId", retry."WaitId"),
                "ActionKey" = COALESCE(EXCLUDED."ActionKey", retry."ActionKey"),
                "GrantVersion" = COALESCE(EXCLUDED."GrantVersion", retry."GrantVersion")
            WHERE retry."TerminalReason" IS NULL AND (NOT {transient} OR retry."NextAttemptAt" <= {now})
            """, ct);

        var stored = await _db.AgentTaskAdmissionRetries.AsNoTracking()
            .SingleOrDefaultAsync(r => r.TaskId == task.Id && r.Revision == revision, ct);
        if (stored?.TerminalReason is not null)
        {
            await SettleAdmissionDatabaseFaultAsync(task.Id, stored, ct);
            return;
        }

        if (reservation is not null && AdmissionPostgresFailure(failure) is { } postgres
            && postgres.SqlState is "40P01" or "40001")
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            if (await IsQueuedRevisionUnlockedAsync(task.Id, revision, ct))
                await WarnCapacityConsumeRefusedAsync(task, postgres.SqlState, ct);
            await tx.CommitAsync(ct);
        }
    }

    private Task<bool> IsQueuedRevisionUnlockedAsync(Guid taskId, Guid revision, CancellationToken ct) =>
        _db.AgentTasks.FromSqlInterpolated(
            $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE SKIP LOCKED")
            .AsNoTracking().AnyAsync(t => t.ConcurrencyToken == revision && t.Status == AgentTaskStatus.Queued, ct);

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
