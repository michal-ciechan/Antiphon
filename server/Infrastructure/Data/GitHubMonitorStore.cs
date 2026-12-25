using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class GitHubMonitorStore(AppDbContext db) : IGitHubMonitorStore
{
    public Task<List<Workflow>> ListActiveWorkflowsAsync(CancellationToken ct) =>
        db.Workflows
            .Include(w => w.Project)
            .Where(w => w.Project.GitHubIntegrationEnabled
                && (w.Status == WorkflowStatus.Running || w.Status == WorkflowStatus.GateWaiting))
            .ToListAsync(ct);

    public Task<List<StageExecution>> ListRecentCompletedExecutionsAsync(Guid workflowId, CancellationToken ct) =>
        db.StageExecutions
            .Where(se => se.WorkflowId == workflowId && se.Status == StageStatus.Completed)
            .OrderByDescending(se => se.CompletedAt)
            .Take(5)
            .ToListAsync(ct);
}
