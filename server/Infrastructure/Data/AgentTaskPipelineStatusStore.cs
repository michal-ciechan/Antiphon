using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskPipelineStatusStore(AppDbContext db) : IAgentTaskPipelineStatusStore
{
    public ISessionRunnerCatalogueStore Catalogue { get; } = new SessionRunnerCatalogueStore(db);

    public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().AnyAsync(project => project.Id == projectId, ct);

    public Task<List<AgentTaskPipelineTaskRow>> ListOpenTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => t.Status == AgentTaskStatus.Queued
                    || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working
                    || t.Status == AgentTaskStatus.Blocked)
            .Select(t => new AgentTaskPipelineTaskRow(
                t.Id, t.Title, t.Role, t.Status, t.CardId, t.AgentName, t.AgentKind, t.ModelLevel,
                t.CreatedAt, t.DispatchedAt, t.CompletedAt, t.AgentSessionId, t.WorkingDirectory,
                t.RepoPath, t.Scope, t.Workspace, t.WorktreeBranch, t.DeliverablePath,
                t.DeliverableRef, t.Complexity, t.FailureReason, t.NextStage, t.NextHandoff, t.RoutingPinId,
                t.RunnerId, t.CapacityWaitRetained, t.ProjectId, t.RemoteWorktreePath))
            .ToListAsync(ct);

    public async Task<List<Guid>> ListStageProjectIdsAsync(CancellationToken ct)
    {
        var stages = db.AgentTasks.AsNoTracking().Where(t => t.CardId != null).Where(AgentTaskRoles.Stage);
        var ofTasks = await stages.Where(t => t.ProjectId != null).Select(t => t.ProjectId!.Value).Distinct().ToListAsync(ct);
        var ofBoards = await db.Boards.AsNoTracking()
            .Where(b => db.Cards.Any(c => c.BoardId == b.Id && stages.Any(t => t.CardId == c.Id)))
            .Select(b => b.ProjectId).Distinct().ToListAsync(ct);
        return ofTasks.Union(ofBoards).ToList();
    }

    public Task<List<AgentTaskPipelineTaskRow>> ListStagesOfOpenCardsAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => db.Cards.Any(c => c.Id == t.CardId && c.ArchivedAt == null && c.Status != CardStatus.Done
                && c.Status != CardStatus.Canceled && c.Status != CardStatus.NeedsDecision))
            .Where(AgentTaskRoles.Stage)
            .Select(t => new AgentTaskPipelineTaskRow(
                t.Id, t.Title, t.Role, t.Status, t.CardId, t.AgentName, t.AgentKind, t.ModelLevel,
                t.CreatedAt, t.DispatchedAt, t.CompletedAt, t.AgentSessionId, t.WorkingDirectory,
                t.RepoPath, t.Scope, t.Workspace, t.WorktreeBranch, t.DeliverablePath,
                t.DeliverableRef, t.Complexity, t.FailureReason, t.NextStage, t.NextHandoff, t.RoutingPinId,
                t.RunnerId, t.CapacityWaitRetained, t.ProjectId, t.RemoteWorktreePath))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AgentTaskPipelineCardRow>> LoadCardsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => cardIds.Contains(c.Id))
            .Select(c => new AgentTaskPipelineCardRow(c.Id, c.BoardId, c.Identifier, c.Title, c.Status,
                c.ArchivedAt, c.Importance, c.Urgency, c.DueAt, c.Position, c.CreatedAt))
            .ToDictionaryAsync(c => c.Id, ct);

    public async Task<AgentTaskPipelineBacklog> SelectBacklogAsync(
        PipelineScope scope, DateTime asOf, CancellationToken ct)
    {
        var selection = await PipelineBacklogSelection.SelectAsync(db, scope, asOf, ct);
        return new AgentTaskPipelineBacklog(
            selection.Candidates.Select(Map).ToList(), selection.Held.Select(Map).ToList(),
            selection.OpenBlockers, selection.BoardIds);

        static AgentTaskPipelineBacklogRow Map(PipelineBacklogSelection.Row r) => new(
            r.Id, r.BoardId, r.Identifier, r.Title, r.Importance, r.Urgency, r.DueAt, r.Position, r.CreatedAt,
            r.LabelsJson);
    }

    public Task<Dictionary<Guid, Guid>> LoadBoardProjectsAsync(List<Guid> boardIds, CancellationToken ct) =>
        db.Boards.AsNoTracking()
            .Where(b => boardIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.ProjectId, ct);

    public Task<List<RoutingPin>> ListActivePinsAsync(DateTime asOf, CancellationToken ct) =>
        db.RoutingPins.AsNoTracking()
            .Where(p => p.ClearedAt == null && (p.NotAfter == null || p.NotAfter > asOf))
            .ToListAsync(ct);

    public Task<int> CountLiveSessionsAsync(string host, CancellationToken ct) =>
        db.AgentSessions.CountAsync(s => s.RunnerId == host
            && (s.Status == SessionStatus.Created || s.Status == SessionStatus.Starting
                || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping), ct);

    public Task<int> CountPendingLaunchesAsync(string host, CancellationToken ct) =>
        db.AgentTasks.CountAsync(t => t.RunnerId == host
            && t.Status == AgentTaskStatus.Queued && t.AgentSessionId == null
            && t.RemoteWorktreePath != null, ct);

    public async Task<List<AgentTaskPipelineHoldEventRow>> ListHoldEventsAsync(List<Guid> ids, CancellationToken ct)
    {
        var rows = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => ids.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Held || e.Type == AgentTaskEventType.Dispatched))
            .Select(e => new { e.AgentTaskId, e.At, e.Id, e.Type, e.Detail })
            .ToListAsync(ct);
        return rows.Select(e => new AgentTaskPipelineHoldEventRow(e.AgentTaskId, e.At, e.Id, e.Type, e.Detail)).ToList();
    }

    public async Task<List<AgentTaskPipelineRunningLandRow>> ListRunningLandsAsync(CancellationToken ct)
    {
        var landRows = await (
            from request in db.AgentTaskLandRequests.AsNoTracking()
            where request.IsPending && request.State == LandRequestState.Running
            join task in db.AgentTasks.AsNoTracking() on request.TaskId equals task.Id
            select new { task.Id, task.RepoPath, task.WorkingDirectory, request.StartedAt })
            .ToListAsync(ct);
        return landRows.Select(r => new AgentTaskPipelineRunningLandRow(r.Id, r.RepoPath, r.WorkingDirectory, r.StartedAt))
            .ToList();
    }

    public Task<Dictionary<Guid, string>> LoadTitlesAsync(List<Guid> distinct, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => distinct.Contains(t.Id))
            .Select(t => new { t.Id, t.Title })
            .ToDictionaryAsync(t => t.Id, t => t.Title, ct);

    public Task<List<AgentTaskPipelineSiblingLandRow>> ListSiblingLandsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId != null
                && cardIds.Contains(t.CardId.Value)
                && t.Workspace == WorkspaceMode.Worktree
                && t.WorktreeBranch != null
                && t.LandRequestedAt != null
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Blocked))
            .Select(t => new AgentTaskPipelineSiblingLandRow(t.Id, t.Title, t.CardId!.Value, t.LandRequestedAt!.Value))
            .ToListAsync(ct);

    public Task<List<AgentTaskPipelineActivityRow>> ListActivityAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => sessionIds.Contains(e.AgentSessionId))
            .GroupBy(e => e.AgentSessionId)
            .Select(g => new AgentTaskPipelineActivityRow(g.Key, g.Max(e => e.Timestamp ?? e.CreatedAt)))
            .ToListAsync(ct);
}
