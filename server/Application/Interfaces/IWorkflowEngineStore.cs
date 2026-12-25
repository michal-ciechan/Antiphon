using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the workflow engine's persistence. Every entity it returns is tracked by the caller's unit of
/// work (in production, the scoped context), so the engine mutates it and <see cref="IUnitOfWork.SaveAsync"/> commits
/// the change; a row already loaded in this unit of work comes back as the same instance.
/// </summary>
public interface IWorkflowEngineStore
{
    Task<WorkflowTemplate?> FindTemplateAsync(Guid templateId, CancellationToken ct);

    Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct);

    /// <summary>The model routings scoped to the template (to resolve a stage's default model).</summary>
    Task<List<ModelRouting>> ListTemplateRoutingsAsync(Guid templateId, CancellationToken ct);

    /// <summary>The workflow alone, without its stages.</summary>
    Task<Workflow?> FindWorkflowAsync(Guid workflowId, CancellationToken ct);

    /// <summary>The workflow with its stages (included in stage order).</summary>
    Task<Workflow?> FindWorkflowWithStagesAsync(Guid workflowId, CancellationToken ct);

    /// <summary>The workflow with its stages, their executions and its project: everything a delete removes or needs.</summary>
    Task<Workflow?> FindWorkflowForDeleteAsync(Guid workflowId, CancellationToken ct);

    /// <summary>
    /// The non-empty git tags of the workflow's completed executions of stages other than <paramref name="excludedStageId"/>,
    /// oldest execution first: the upstream artifacts a stage reads.
    /// </summary>
    Task<List<string>> ListUpstreamArtifactTagsAsync(Guid workflowId, Guid excludedStageId, CancellationToken ct);

    void AddWorkflow(Workflow workflow);

    void AddStage(Stage stage);

    void AddExecution(StageExecution execution);

    /// <summary>
    /// Stages the removal of a workflow loaded by <see cref="FindWorkflowForDeleteAsync"/>: its stage executions, its
    /// stages, then the workflow. The next save deletes them together.
    /// </summary>
    void RemoveWorkflowGraph(Workflow workflow);
}
