using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SettlementSyncRecoveryStore(AppDbContext db) : ISettlementSyncRecoveryStore
{
    public bool HasPendingChanges => db.ChangeTracker.HasChanges();

    public Task<List<DueSettlementSyncDebt>> ListDueAsync(DateTime now, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking()
            .Where(d => (d.State == AgentTaskSyncDebtState.Pending && d.NextAttemptAt <= now)
                || (d.State == AgentTaskSyncDebtState.Held
                    && (d.NextAttemptAt == null || d.NextAttemptAt <= now)))
            .OrderBy(d => d.NextAttemptAt).ThenBy(d => d.Id).Take(32)
            .Select(d => new DueSettlementSyncDebt(d, db.AgentTaskLandings.AsNoTracking()
                .Where(l => l.TaskId == d.TaskId && l.OriginalSourceSha == d.SourceSha
                    && l.RepositoryPath == d.RepositoryPath && l.SourceFullRef == d.FullRef
                    && (d.EndpointFingerprint == null || l.RemoteFingerprint == d.EndpointFingerprint)
                    && l.RemoteName == "origin" && l.DestinationFullRef == "refs/heads/master"
                    && l.RemoteConfirmedAt != null
                    && (l.Publication == LandPublicationOutcome.Landed || l.Publication == LandPublicationOutcome.AlreadyPresent))
                .ToList())).AsSingleQuery().ToListAsync(ct);

    public Task<AgentTaskSyncDebt?> FindDebtAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);

    public Task<AgentTaskSyncDebt> GetDebtAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking().SingleAsync(d => d.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<bool> HasRetirementAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.TaskWorktreeRetirements.AsNoTracking().AnyAsync(r => r.TaskId == taskId && r.TaskAttempt == attempt, ct);

    public Task<int> PaceClaimAsync(AgentTaskSyncDebt debt, DateTime next, DateTime due, CancellationToken ct) =>
        db.AgentTaskSyncDebts.Where(d => d.Id == debt.Id && d.Revision == debt.Revision
            && d.Attempts == debt.Attempts && d.NextAttemptAt == debt.NextAttemptAt)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.NextAttemptAt, next)
                .SetProperty(d => d.UpdatedAt, due)
                .SetProperty(d => d.Revision, d => d.Revision + 1), ct);

    public Task<int> BeginAttemptAsync(AgentTaskSyncDebt debt, DateTime next, DateTime now, CancellationToken ct) =>
        PendingClaim(debt)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.Attempts, d => d.Attempts + 1)
                .SetProperty(d => d.NextAttemptAt, next)
                .SetProperty(d => d.UpdatedAt, now), ct);

    public Task<int> SaveResultAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime? next, DateTime? readyAt, string? confirmed, DateTime now, CancellationToken ct) =>
        PendingClaim(debt)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.State, state)
                .SetProperty(d => d.ReasonCode, reason)
                .SetProperty(d => d.NextAttemptAt, next)
                .SetProperty(d => d.SourceReadyAt, readyAt)
                .SetProperty(d => d.ConfirmedSha, confirmed)
                .SetProperty(d => d.UpdatedAt, now)
                .SetProperty(d => d.Revision, d => d.Revision + 1), ct);

    public Task<int> MarkTerminalAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime? next, DateTime now, CancellationToken ct) =>
        db.AgentTaskSyncDebts.Where(d => d.Id == debt.Id && d.Revision == debt.Revision
            && d.State == debt.State)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.State, state)
                .SetProperty(d => d.ReasonCode, reason)
                .SetProperty(d => d.NextAttemptAt, next)
                .SetProperty(d => d.UpdatedAt, now)
                .SetProperty(d => d.Revision, d => d.Revision + 1), ct);

    public Task<int> RescheduleHeldAsync(Guid id, long revision, DateTime recheck, DateTime due, CancellationToken ct) =>
        db.AgentTaskSyncDebts.Where(d => d.Id == id && d.Revision == revision
            && d.State == AgentTaskSyncDebtState.Held)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.NextAttemptAt, recheck)
                .SetProperty(d => d.UpdatedAt, due)
                .SetProperty(d => d.Revision, d => d.Revision + 1), ct);

    public Task<int> MarkExhaustedReadyAsync(Guid id, long revision, string sourceSha, DateTime due, CancellationToken ct) =>
        db.AgentTaskSyncDebts.Where(d => d.Id == id && d.Revision == revision
            && d.State == AgentTaskSyncDebtState.Held
            && d.ReasonCode == RemoteSettlementSyncReasons.SettlementSyncAttemptsExhausted)
            .ExecuteUpdateAsync(u => u
                .SetProperty(d => d.State, AgentTaskSyncDebtState.Ready)
                .SetProperty(d => d.ReasonCode, RemoteSettlementSyncReasons.SettlementSyncReady)
                .SetProperty(d => d.ConfirmedSha, sourceSha)
                .SetProperty(d => d.SourceReadyAt, due)
                .SetProperty(d => d.NextAttemptAt, (DateTime?)null)
                .SetProperty(d => d.UpdatedAt, due)
                .SetProperty(d => d.Revision, d => d.Revision + 1), ct);

    private IQueryable<AgentTaskSyncDebt> PendingClaim(AgentTaskSyncDebt debt) =>
        db.AgentTaskSyncDebts.Where(d => d.Id == debt.Id
            && d.Revision == debt.Revision
            && d.State == AgentTaskSyncDebtState.Pending
            && d.SourceSha == debt.SourceSha
            && d.Attempt == debt.Attempt);
}
