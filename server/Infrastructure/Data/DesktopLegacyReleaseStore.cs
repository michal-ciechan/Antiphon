using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DesktopLegacyReleaseStore(AppDbContext db) : IDesktopLegacyReleaseStore
{
    private static readonly AgentTaskStatus[] Open =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];
    private static readonly SessionStatus[] LiveSession =
        [SessionStatus.Created, SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    public Task<bool> HasRecentRunAsync(string scope, DateTime after, CancellationToken ct) =>
        db.WorktreeResidueRuns.AnyAsync(r => r.StartedAt > after && r.Scope == scope && !r.Preview, ct);

    public void AddRun(WorktreeResidueRun run) => db.WorktreeResidueRuns.Add(run);

    public void AddRunCandidate(WorktreeResidueRunCandidate row) => db.WorktreeResidueRunCandidates.Add(row);

    public void AddCursor(WorktreeResidueCandidateCursor cursor) => db.WorktreeResidueCandidateCursors.Add(cursor);

    public async Task<WorktreeResidueCandidateCursor> AddOrLoadCursorAsync(
        WorktreeResidueCandidateCursor cursor, CancellationToken ct)
    {
        // The unique key is CandidateKey. A concurrent insert leaves that stored row; this context then tracks it.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WorktreeResidueCandidateCursors"
                ("Id", "CandidateKey", "LastEvaluatedAt", "NotBefore", "EvidenceDigest", "LastOutcomeKey")
            VALUES ({cursor.Id}, {cursor.CandidateKey}, {cursor.LastEvaluatedAt}, {cursor.NotBefore}, {cursor.EvidenceDigest}, {cursor.LastOutcomeKey})
            ON CONFLICT ("CandidateKey") DO NOTHING
            """, ct);
        return await db.WorktreeResidueCandidateCursors.SingleAsync(c => c.CandidateKey == cursor.CandidateKey, ct);
    }

    public Task<List<AgentTask>> ListCandidatesAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Workspace == WorkspaceMode.Worktree && t.WorktreePath != null
                && !db.TaskWorktreeRetirements.Any(r => r.TaskId == t.Id && r.TaskAttempt == t.Attempt
                    && r.State == WorktreeRetirementState.Complete))
            .OrderBy(t => t.CompletedAt).ThenBy(t => t.Id)
            .ToListAsync(ct);

    public async Task<List<DesktopLegacyReleaseKey>> ListActiveReleasesAsync(CancellationToken ct) =>
        (await db.TaskWorktreeRetirements.AsNoTracking().Where(r => r.Active)
            .Select(r => new { r.TaskId, r.TaskAttempt }).ToListAsync(ct))
        .Select(r => new DesktopLegacyReleaseKey(r.TaskId, r.TaskAttempt)).ToList();

    public Task<List<WorktreeResidueCandidateCursor>> ListCursorsAsync(string[] keys, CancellationToken ct) =>
        db.WorktreeResidueCandidateCursors.Where(c => keys.Contains(c.CandidateKey)).ToListAsync(ct);

    public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);

    public Task<TaskWorktreeRetirement?> FindActiveReleaseAsync(Guid taskId, int attempt, CancellationToken ct) =>
        db.TaskWorktreeRetirements
            .SingleOrDefaultAsync(r => r.TaskId == taskId && r.TaskAttempt == attempt && r.Active, ct);

    public Task<TaskWorktreeRetirement> GetRetirementAsync(Guid retirementId, CancellationToken ct) =>
        db.TaskWorktreeRetirements.SingleAsync(r => r.Id == retirementId, ct);

    public async Task<List<Guid>> ListPendingLandTaskIdsAsync(Guid? taskId, CancellationToken ct) =>
        (await db.AgentTaskLandRequests.AsNoTracking()
            .Where(r => r.IsPending && (taskId == null || r.TaskId == taskId || r.RecoverySourceTaskId == taskId))
            .Select(r => new { r.TaskId, r.RecoverySourceTaskId }).ToListAsync(ct))
        .SelectMany(r => r.RecoverySourceTaskId is { } source ? new[] { r.TaskId, source } : [r.TaskId]).ToList();

    public Task<List<Guid>> ListUnpaidSyncDebtTaskIdsAsync(Guid? taskId, CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking()
            .Where(SyncDebtRetentionPolicy.Unpaid)
            .Where(d => taskId == null || d.TaskId == taskId).Select(d => d.TaskId).ToListAsync(ct);

    public Task<List<DesktopLegacyOpenTaskRow>> ListOpenTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => Open.Contains(t.Status))
            .Select(t => new DesktopLegacyOpenTaskRow(t.Id, t.WorktreePath, t.ParentTaskId, t.WorktreeBaseRef,
                t.WorktreeBaseRequestedRef, t.RequestedWorktreeBaseTaskId, t.ReviewSubjectTaskId,
                t.VerificationSubjectTaskId, t.FollowUpOfTaskId)).ToListAsync(ct);

    public Task<List<Guid>> ListLiveSessionIdsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => LiveSession.Contains(s.Status)).Select(s => s.Id).ToListAsync(ct);

    public Task<List<Guid>> ListLiveSessionTaskIdsAsync(List<Guid> liveSessionIds, Guid? taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentSessionId != null && liveSessionIds.Contains(e.AgentSessionId.Value)
                && (taskId == null || e.AgentTaskId == taskId))
            .Select(e => e.AgentTaskId).Distinct().ToListAsync(ct);

    public Task<List<string>> ListSystemReleaseRepositoriesAsync(CancellationToken ct) =>
        db.TaskWorktreeRetirements.AsNoTracking()
            .Where(r => r.CallerIdentity == DesktopWorkspaceRepresentation.SystemCallerIdentity)
            .Select(r => r.RepositoryPath).Distinct().ToListAsync(ct);

    public async Task<List<DesktopLegacyReleaseState>> ListSystemReleaseStatesAsync(string repository, CancellationToken ct) =>
        (await db.TaskWorktreeRetirements.AsNoTracking()
            .Where(r => db.TaskWorktreeRetirements.Any(s => s.TaskId == r.TaskId && s.RepositoryPath == repository
                && s.CallerIdentity == DesktopWorkspaceRepresentation.SystemCallerIdentity))
            .Select(r => new { r.TaskId, r.State, r.RetirementCompletedAt }).ToListAsync(ct))
        .Select(r => new DesktopLegacyReleaseState(r.TaskId, r.State, r.RetirementCompletedAt)).ToList();

    public void DetachFailedWork()
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
            if (entry.State != EntityState.Unchanged && entry.Entity is not (WorktreeResidueRun
                    or WorktreeResidueRunCandidate or WorktreeResidueCandidateCursor))
                entry.State = EntityState.Detached;
    }
}
