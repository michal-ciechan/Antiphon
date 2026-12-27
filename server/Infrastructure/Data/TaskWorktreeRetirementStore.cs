using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskWorktreeRetirementStore(AppDbContext db) : ITaskWorktreeRetirementStore
{
    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<TaskWorktreeRetirement?> FindActiveForUpdateAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.TaskWorktreeRetirements.SingleOrDefaultAsync(
            r => r.TaskId == taskId && r.TaskAttempt == attempt && r.Active, ct);

    public Task<TaskWorktreeRetirement?> FindReleaseAsync(Guid taskId, Guid retirementId, CancellationToken ct) =>
        db.TaskWorktreeRetirements.SingleOrDefaultAsync(r => r.Id == retirementId && r.TaskId == taskId, ct);

    public Task<WorktreeResidueRun?> FindRunAsync(Guid runId, CancellationToken ct) =>
        db.WorktreeResidueRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);

    public Task<int> CountCandidatesAsync(Guid runId, CancellationToken ct) =>
        db.WorktreeResidueRunCandidates.CountAsync(c => c.RunId == runId, ct);

    public async Task<IReadOnlyList<WorktreeResidueRunCandidate>> ReadCandidatesAsync(Guid runId, int skip, int limit, CancellationToken ct) =>
        await db.WorktreeResidueRunCandidates.AsNoTracking()
            .Where(c => c.RunId == runId)
            .OrderBy(c => c.EvaluatedAt).ThenBy(c => c.Id)
            .Skip(skip).Take(limit)
            .ToListAsync(ct);

    public Task<TaskWorktreeRetirement?> ReadActiveAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.TaskWorktreeRetirements.AsNoTracking()
            .SingleOrDefaultAsync(r => r.TaskId == taskId && r.TaskAttempt == attempt && r.Active, ct);

    public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public async Task<TaskWorktreeRetirement> RefreshReleaseAsync(TaskWorktreeRetirement retirement, CancellationToken ct)
    {
        if (db.Entry(retirement).State == EntityState.Detached)
            retirement = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == retirement.Id, ct);
        else
            await db.Entry(retirement).ReloadAsync(ct);
        return retirement;
    }

    public Task<bool> HasFollowUpAsync(Guid taskId, AgentTaskStatus[] statuses, CancellationToken ct) =>
        new WorkspaceSlotReleaseStore(db).HasFollowUpAsync(taskId, statuses, ct);

    public Task<bool> HasCompletedRemovalAsync(Guid retirementId, Guid durableIntent, Guid durableAttempt, bool branchRemoved, CancellationToken ct) =>
        db.TaskWorktreeRetirementAttempts.AsNoTracking().AnyAsync(a =>
                a.Id == durableAttempt && a.RetirementId == retirementId && a.CommandIntentId == durableIntent
                && a.DirectoryRemoved == true && a.RegistrationRemoved == true && a.BranchRemoved == branchRemoved
                && a.Residue == null && a.FinishedAt != null, ct);

    public Task<WorktreeResidueCandidateCursor?> ReadCursorAsync(string key, CancellationToken ct) =>
        db.WorktreeResidueCandidateCursors.AsNoTracking()
            .SingleOrDefaultAsync(c => c.CandidateKey == key, ct);

    public Task<string?> ReadRunnerIdAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => t.RunnerId).SingleOrDefaultAsync(ct);

    public async Task<AgentTask?> RefreshTaskAsync(Guid taskId, CancellationToken ct)
    {
        var task = await db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (task is not null) await db.Entry(task).ReloadAsync(ct);
        return task;
    }

    public Task<TaskWorktreeRetirementAttempt?> FindLatestAttemptAsync(Guid retirementId, CancellationToken ct) =>
        db.TaskWorktreeRetirementAttempts
            .Where(a => a.RetirementId == retirementId)
            .OrderByDescending(a => a.AttemptNumber)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<RetirementWorkspaceOwner>> ListWorkspaceOwnersAsync(CancellationToken ct) =>
        await db.AgentTasks.AsNoTracking()
            .Where(t => t.WorktreePath != null)
            .Select(t => new RetirementWorkspaceOwner(t.Id, t.WorktreePath, t.WorktreeBranch))
            .ToListAsync(ct);

    public async Task<bool> HasRecoveryDebtAsync(Guid taskId, CancellationToken ct)
    {
        if (await db.AgentTaskLandRequests.AnyAsync(r => r.TaskId == taskId && r.IsPending, ct))
            return true;
        if (await db.AgentTaskLandings.AnyAsync(o => o.TaskId == taskId, ct))
            return true;
        return false;
    }

    public void AddRelease(TaskWorktreeRetirement row) => db.TaskWorktreeRetirements.Add(row);

    public void DetachRelease(TaskWorktreeRetirement row) => db.Entry(row).State = EntityState.Detached;

    public void AddAttempt(TaskWorktreeRetirementAttempt attempt) => db.TaskWorktreeRetirementAttempts.Add(attempt);
}
