using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorktreeRemovalEvidenceStore(AppDbContext db) : IWorktreeRemovalEvidenceStore
{
    public Task<AgentTaskLanding?> ReadLandingAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, ct);

    public Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public async Task<IReadOnlyList<AgentTask>> ReadTasksByShortIdAsync(string shortId, CancellationToken ct)
    {
        // A range of ids, so that the primary key answers it.
        var first = Guid.Parse(shortId + "-0000-0000-0000-000000000000");
        var last = Guid.Parse(shortId + "-ffff-ffff-ffff-ffffffffffff");
        return await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id.CompareTo(first) >= 0 && t.Id.CompareTo(last) <= 0).Take(2).ToListAsync(ct);
    }

    public Task<bool> IsWorktreeRecordedAsync(string worktreePath, string branch, CancellationToken ct)
    {
        // Without case everywhere: on Windows it is the same folder, elsewhere it only holds one folder too many.
        var path = worktreePath.ToLower();
        var name = branch.ToLower();
        var fullRef = "refs/heads/" + name;
        return db.AgentTasks.AsNoTracking().AnyAsync(t =>
            t.WorktreePath != null && t.WorktreePath.ToLower() == path
            || t.WorktreeBranch != null && (t.WorktreeBranch.ToLower() == name || t.WorktreeBranch.ToLower() == fullRef), ct);
    }

    public async Task<IReadOnlyList<VerificationExecution>> ReadExecutionsAsync(Guid taskId, CancellationToken ct) =>
        await db.VerificationExecutions.AsNoTracking().Where(e => e.TaskId == taskId).ToListAsync(ct);

    public Task<bool> HasLiveSessionAsync(IReadOnlyList<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => sessionIds.Contains(s.Id)
            && (s.Status == SessionStatus.Running || s.Status == SessionStatus.Starting), ct);

    public Task<bool> HasLiveAgentAsync(Guid? agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().AnyAsync(a => a.Id == agentId
            && (a.Status == AgentStatus.Running || a.PoolIdleSince != null), ct);

    public async Task<IReadOnlyList<string?>> ReadLivePathsAsync(Guid taskId, CancellationToken ct)
    {
        var livePaths = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running || s.Status == SessionStatus.Starting)
            .Select(s => (string?)s.Cwd).ToListAsync(ct);
        livePaths.AddRange(await db.AgentTasks.AsNoTracking().Where(t => t.Id != taskId
                && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
            .Select(t => t.WorktreePath ?? t.WorkingDirectory).ToListAsync(ct));
        livePaths.AddRange(await db.Agents.AsNoTracking().Where(a => a.Status == AgentStatus.Running || a.PoolIdleSince != null)
            .Select(a => a.WorkingDirectory).ToListAsync(ct));
        return livePaths;
    }

    public Task<TaskWorktreeRetirement?> ReadRetirementAsync(Guid? id, CancellationToken ct) =>
        db.TaskWorktreeRetirements.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);

    public Task<bool> HasCardDoneIntentAsync(Guid retirementId, Guid? commandIntentId, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.AsNoTracking().AnyAsync(e =>
            e.Target.RetirementId == retirementId && e.OperationId != null && e.OperationId == commandIntentId
            && e.State != CardWorktreeCleanupEndpointState.Revoked, ct);

    public Task<CardWorktreeCleanupEndpoint?> ReadEndpointAsync(Guid id, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.AsNoTracking().Include(e => e.Target).ThenInclude(t => t.Cleanup)
            .SingleOrDefaultAsync(e => e.Id == id, ct);

    public Task<bool> HasPendingCleanupAsync(Guid operationId, Guid taskId, Guid publicationId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().AnyAsync(r => r.Id == operationId && r.TaskId == taskId
            && r.IsPending && r.CleanupOnly && r.RequiredLandingOperationId == publicationId, ct);

    public async Task<IReadOnlyList<WorkspaceUseReservation>> ReadHistoricalFencesAsync(Guid taskId, CancellationToken ct) =>
        await db.WorkspaceUseReservations.AsNoTracking().Where(r => r.Active
            && r.TaskId == taskId && r.Kind == WorkspaceReservationKind.HistoricalFence).ToListAsync(ct);

    public Task<bool> HasRetirementReservationAsync(Guid retirementId, CancellationToken ct) =>
        db.WorkspaceUseReservations.AsNoTracking().AnyAsync(r => r.Active
            && r.RetirementId == retirementId && r.Kind == WorkspaceReservationKind.Retirement, ct);

    public Task<IReadOnlyList<string>> ReadArtifactRootPathsAsync(Guid cleanupId, CancellationToken ct) =>
        new CardWorktreeMirrorCleanupStore(db).ListArtifactRootPathsAsync(cleanupId, ct);

    public Task<AgentTask?> LockTaskForRemovalAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated($"""SELECT * FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
}
