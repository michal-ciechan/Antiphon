using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkflowEngineStore(AppDbContext db) : IWorkflowEngineStore
{
    public Task<WorkflowTemplate?> FindTemplateAsync(Guid templateId, CancellationToken ct) =>
        db.WorkflowTemplates.FirstOrDefaultAsync(t => t.Id == templateId, ct);

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.FirstOrDefaultAsync(p => p.Id == projectId, ct);

    public Task<List<ModelRouting>> ListTemplateRoutingsAsync(Guid templateId, CancellationToken ct) =>
        db.ModelRoutings
            .Where(r => r.WorkflowTemplateId == templateId)
            .ToListAsync(ct);

    public Task<Workflow?> FindWorkflowAsync(Guid workflowId, CancellationToken ct) =>
        db.Workflows.FirstOrDefaultAsync(w => w.Id == workflowId, ct);

    public Task<Workflow?> FindWorkflowWithStagesAsync(Guid workflowId, CancellationToken ct) =>
        db.Workflows
            .Include(w => w.Stages.OrderBy(s => s.StageOrder))
            .FirstOrDefaultAsync(w => w.Id == workflowId, ct);

    public Task<Workflow?> FindWorkflowForDeleteAsync(Guid workflowId, CancellationToken ct) =>
        db.Workflows
            .Include(w => w.Stages)
                .ThenInclude(s => s.StageExecutions)
            .Include(w => w.Project)
            .FirstOrDefaultAsync(w => w.Id == workflowId, ct);

    public Task<List<string>> ListUpstreamArtifactTagsAsync(Guid workflowId, Guid excludedStageId, CancellationToken ct) =>
        db.StageExecutions
            .Where(se => se.WorkflowId == workflowId
                && se.Status == StageStatus.Completed
                && se.StageId != excludedStageId)
            .OrderBy(se => se.StartedAt)
            .Select(se => se.GitTagName ?? string.Empty)
            .Where(tag => !string.IsNullOrEmpty(tag))
            .ToListAsync(ct);

    public void AddWorkflow(Workflow workflow) => db.Workflows.Add(workflow);

    public void AddStage(Stage stage) => db.Stages.Add(stage);

    public void AddExecution(StageExecution execution) => db.StageExecutions.Add(execution);

    public void RemoveWorkflowGraph(Workflow workflow)
    {
        foreach (var stage in workflow.Stages)
            db.StageExecutions.RemoveRange(stage.StageExecutions);

        db.Stages.RemoveRange(workflow.Stages);
        db.Workflows.Remove(workflow);
    }
}
