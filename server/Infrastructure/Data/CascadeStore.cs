using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CascadeStore(AppDbContext db) : ICascadeStore
{
    public Task<Workflow?> FindWorkflowWithStagesAsync(Guid workflowId, CancellationToken ct) =>
        db.Workflows
            .Include(w => w.Stages.OrderBy(s => s.StageOrder))
            .FirstOrDefaultAsync(w => w.Id == workflowId, ct);

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);

    public Task<List<string>> ListUpstreamArtifactTagsAsync(Guid workflowId, Guid stageId, CancellationToken ct) =>
        db.StageExecutions
            .Where(se => se.WorkflowId == workflowId
                && se.Status == StageStatus.Completed
                && se.StageId != stageId)
            .OrderBy(se => se.StartedAt)
            .Select(se => se.GitTagName ?? string.Empty)
            .Where(tag => !string.IsNullOrEmpty(tag))
            .ToListAsync(ct);

    public void AddStageExecution(StageExecution execution) => db.StageExecutions.Add(execution);

    public void AddGateDecision(GateDecision decision) => db.GateDecisions.Add(decision);
}
