using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HomeTaskStore(AppDbContext db) : IHomeTaskStore
{
    public Task<List<HomeTaskCardRow>> ListCardsAsync(DateTime doneSince, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.ArchivedAt == null)
            .Where(c => (c.Status != CardStatus.Done && c.Status != CardStatus.Canceled)
                        || c.CompletedAt >= doneSince)
            .Select(c => new HomeTaskCardRow(
                c.Id,
                c.Identifier,
                c.Title,
                c.TerminalReason,
                c.Status,
                c.Importance,
                c.Urgency,
                c.DueAt,
                c.UrgentSince,
                c.Position,
                c.BoardId,
                c.OwnerSessionId,
                c.ActiveWorkflowRun != null ? c.ActiveWorkflowRun.Status : (CardWorkflowRunStatus?)null,
                c.ActiveWorkflowRun != null && c.ActiveWorkflowRun.CurrentStage != null
                    ? c.ActiveWorkflowRun.CurrentStage.Name
                    : null,
                c.Board.Project.LocalRepositoryPath,
                c.AssignedAgent != null ? c.AssignedAgent.WorkingDirectory : null,
                c.CurrentWorktree != null ? c.CurrentWorktree.Path : null,
                c.CreatedAt,
                c.StartedAt,
                c.UpdatedAt,
                c.CompletedAt,
                c.RequiredPlatform))
            .ToListAsync(ct);

    public Task<List<HomeTaskBoundRow>> ListBoundTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId != null)
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new HomeTaskBoundRow(
                t.CardId!.Value,
                t.Id,
                t.Role,
                t.Status,
                t.AgentKind,
                t.ModelLevel,
                t.AgentId,
                t.AgentName,
                t.AgentSessionId,
                t.CostUsd,
                t.DispatchedAt,
                t.CompletedAt,
                t.CreatedAt,
                t.RepoPath,
                t.WorkingDirectory,
                t.RequiredPlatform,
                t.RunnerId,
                t.ObservedPlatform,
                t.DesktopWorkspaceKind))
            .ToListAsync(ct);

    public Task<List<HomeTaskOwnerAgentRow>> ListOwnerAgentsAsync(string[] sessionKeys, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && sessionKeys.Contains(a.PersistentSessionId))
            .Select(a => new HomeTaskOwnerAgentRow(a.Id, a.PersistentSessionId))
            .ToListAsync(ct);

    public Task<List<HomeTaskUnboundRow>> ListUnboundTasksAsync(DateTime doneSince, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId == null)
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => (t.Status != AgentTaskStatus.Succeeded
                         && t.Status != AgentTaskStatus.Failed
                         && t.Status != AgentTaskStatus.Canceled)
                        || t.CompletedAt >= doneSince)
            .Select(t => new HomeTaskUnboundRow(
                t.Id,
                t.Title,
                t.Status,
                t.Role,
                t.AgentKind,
                t.ModelLevel,
                t.EscalatedFrom,
                t.CostUsd,
                t.AgentId,
                t.AgentName,
                t.AgentSessionId,
                t.ReadAt,
                t.DeliverablePath,
                t.DeliverableRef,
                t.WorkingDirectory,
                t.RepoPath,
                t.WorktreePath,
                t.CreatedAt,
                t.DispatchedAt,
                t.CompletedAt,
                t.RequiredPlatform,
                t.RunnerId,
                t.ObservedPlatform,
                t.DesktopWorkspaceKind))
            .ToListAsync(ct);
}
