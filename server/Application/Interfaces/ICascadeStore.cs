using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and adds behind <c>CascadeService</c>, on the scoped context; the caller's unit of
/// work saves them. The workflow (with its stages) and the project are read tracked, as the service edits them.
/// </summary>
public interface ICascadeStore
{
    /// <summary>The workflow with its stages in stage order, tracked, or null.</summary>
    Task<Workflow?> FindWorkflowWithStagesAsync(Guid workflowId, CancellationToken ct);

    /// <summary>The project, tracked, or null.</summary>
    Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct);

    /// <summary>
    /// The non-empty git tags of the workflow's Completed executions of every stage other than <paramref name="stageId"/>,
    /// in start order.
    /// </summary>
    Task<List<string>> ListUpstreamArtifactTagsAsync(Guid workflowId, Guid stageId, CancellationToken ct);

    void AddStageExecution(StageExecution execution);

    void AddGateDecision(GateDecision decision);
}
