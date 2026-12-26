using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentTaskLandStore"/> over the caller's context. Each query is the one
/// <c>AgentTaskLandService</c> ran. The task row lock and the broken-target <c>ExecuteUpdate</c> stay on the
/// transaction ports.
/// </summary>
public sealed class AgentTaskLandStore : IAgentTaskLandStore
{
    private readonly AppDbContext db;

    public AgentTaskLandStore(AppDbContext db)
    {
        this.db = db;
        Approvals = new LandApprovalStore(db);
        WorkspaceContexts = new TaskWorkspaceContextStore(db);
        Sources = new AgentTaskLandSourceStore(db);
        Requests = new AgentTaskLandRequestStore(db);
        RefProtection = new RefProtectionReader(db);
        LandingOperations = new LandingOperationReader(db);
    }

    public ILandApprovalStore Approvals { get; }

    public ITaskWorkspaceContextStore WorkspaceContexts { get; }

    public IAgentTaskLandSourceStore Sources { get; }

    public IAgentTaskLandRequestStore Requests { get; }

    public IRefProtectionReader RefProtection { get; }

    public ILandingOperationReader LandingOperations { get; }

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<AgentTask?> FindTaskUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task ReloadAsync(object entity, CancellationToken ct) => db.Entry(entity).ReloadAsync(ct);

    public Task<bool> ResumeConflictPendingAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().AnyAsync(r => r.Id == requestId
            && r.IsPending && r.State == LandRequestState.NeedsResolution
            && r.RecoveryMode == LandRecoveryMode.None, ct);

    public Task<AgentTaskLanding?> FindLandingUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, ct);

    public Task<AgentTaskLanding?> FindLandingTrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandings.SingleOrDefaultAsync(o => o.Id == id, ct);

    public Task<AgentTaskLanding> GetLandingUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == id, ct);

    public Task<bool> AnyPendingRequestAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskLandRequests.AnyAsync(r => r.TaskId == taskId && r.IsPending, ct);

    public Task<List<AgentTask>> ListLiveMergeHelpersAsync(Guid parentId, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.ParentTaskId == parentId && t.Role == AgentTaskRole.Merge
                && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
            .ToListAsync(ct);

    public Task<bool> CancelHelperSessionLiveAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.EndedAt == null
            && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running
                || s.Status == SessionStatus.Stopping), ct);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);

    public void AddRequest(AgentTaskLandRequest request) => db.AgentTaskLandRequests.Add(request);

    public void AddNotification(AgentTaskLandNotification notification) =>
        db.AgentTaskLandNotifications.Add(notification);

    public void AddStage(StageOutcome outcome) => db.StageOutcomes.Add(outcome);

    public Task<CardWorktreeCleanupEndpoint> GetEndpointUntrackedAsync(Guid id, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.AsNoTracking().Include(e => e.Target).SingleAsync(e => e.Id == id, ct);

    public Task<AgentTaskLandRequest?> FindRequestUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);

    public Task<AgentTaskLandRequest> GetRequestAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskLandRequests.SingleAsync(r => r.Id == id, ct);

    public AgentTaskEvent? FindTrackedTerminal(Guid taskId, Guid requestId) =>
        db.ChangeTracker.Entries<AgentTaskEvent>().Select(e => e.Entity)
            .Where(e => e.AgentTaskId == taskId && e.LandRequestId == requestId && e.IsLandTerminal)
            .OrderBy(e => e.At).LastOrDefault();

    public AgentTaskLanding? FindTrackedLanding(Guid id) =>
        db.ChangeTracker.Entries<AgentTaskLanding>().Select(e => e.Entity).FirstOrDefault(o => o.Id == id);

    public Task<List<AgentTask>> ListWriterCandidatesAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id != taskId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                || t.Status == AgentTaskStatus.Blocked))
            .Where(AgentTaskRoles.NotSpecialist).ToListAsync(ct);

    public Task<bool> MergeHelperSessionLiveAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId
            && s.EndedAt == null && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running), ct);

    public Task<bool> HasUserPromptAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(t =>
            t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt, ct);

    public async Task<List<LandSiblingRow>> ListSiblingWorktreesAsync(AgentTask task, CancellationToken ct)
    {
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => t.Id != task.Id
                && t.CardId == task.CardId
                && t.Workspace == WorkspaceMode.Worktree
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Blocked)
                && t.WorktreeBranch != null)
            .Select(t => new { t.Id, t.WorktreeBranch, t.RepoPath, t.WorktreePath })
            .ToListAsync(ct);
        return rows.Select(t => new LandSiblingRow(t.Id, t.WorktreeBranch, t.RepoPath, t.WorktreePath)).ToList();
    }

    public Task<string?> ReadCardIdentifierAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == cardId).Select(c => c.Identifier).FirstOrDefaultAsync(ct);

    public Task<List<Guid>> ListCompletedSiblingIdsAsync(IReadOnlyCollection<Guid> siblingIds, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => siblingIds.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Landed || e.Type == AgentTaskEventType.LandedWithResidue))
            .Select(e => e.AgentTaskId).Distinct().ToListAsync(ct);

    public Task<List<AgentTask>> ListStaleLandTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.LandRequestedAt != null
                && t.Status != AgentTaskStatus.Succeeded
                && t.Status != AgentTaskStatus.Blocked)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListSweepCandidatesAsync(CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.LandRequestedAt != null
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Blocked
                    || t.Status == AgentTaskStatus.Failed)
                && t.Workspace == WorkspaceMode.Worktree)
            .ToListAsync(ct);

    private IQueryable<AgentTaskLanding> Carriers(AgentTaskLandRequest request) =>
        from op in db.AgentTaskLandings.AsNoTracking()
        join carrier in db.AgentTasks on op.TaskId equals carrier.Id
        where carrier.Id != request.TaskId && carrier.Role == AgentTaskRole.Merge
            && op.RepositoryPath == request.RepositoryPathSnapshot && op.RemoteName == "origin"
            && op.DestinationFullRef == request.TargetFullRefSnapshot && op.ConfirmationMethod != null
            && op.Publication == LandPublicationOutcome.Landed && op.RemoteConfirmedAt >= request.RequestedAt
        orderby op.RemoteConfirmedAt descending, op.Id descending
        select op;

    public Task<Guid?> LatestCarrierIdAsync(AgentTaskLandRequest request, CancellationToken ct) =>
        Carriers(request).Select(op => (Guid?)op.Id).FirstOrDefaultAsync(ct);

    public Task<AgentTaskLanding?> FindCarrierAsync(AgentTaskLandRequest request, string tip, CancellationToken ct) =>
        Carriers(request).FirstOrDefaultAsync(op => op.VerifiedSourceSha == tip, ct);

    public Task<WorktreeCleanupAttempt> GetCleanupAttemptAsync(Guid id, CancellationToken ct) =>
        db.WorktreeCleanupAttempts.SingleAsync(a => a.Id == id, ct);

    public StageOutcome? FindAddedCleanupStage(Guid taskId) =>
        db.StageOutcomes.Local.LastOrDefault(s => s.SubjectTaskId == taskId
            && s.Stage == OrchestrationStage.Cleanup && db.Entry(s).State == EntityState.Added);

    public Task<CardWorktreeCleanupEndpoint?> FindCleanupEndpointTrackedAsync(
        Guid requestId, Guid operationId, Guid taskId, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.Include(e => e.Target).SingleOrDefaultAsync(e =>
            e.OperationId == requestId && e.Target.LandingOperationId == operationId && e.Target.TaskId == taskId, ct);

    public Task<bool> LandingAlreadyReportedAsync(Guid taskId, Guid operationId, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId
            && e.LandingOperationId == operationId && (e.Type == AgentTaskEventType.Landed
                || e.Type == AgentTaskEventType.LandedWithResidue || e.Type == AgentTaskEventType.AlreadyPresent), ct);

    public Task<bool> AnyHeldNotificationAsync(Guid requestId, CancellationToken ct) =>
        db.AgentTaskLandNotifications.AsNoTracking()
            .AnyAsync(n => n.RequestId == requestId && n.Kind == LandNotificationKind.Held, ct);
}
