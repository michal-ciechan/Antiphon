using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>GitHubMonitorService</c>'s poll, on the poll's scope context.
/// </summary>
public interface IGitHubMonitorStore
{
    /// <summary>Running or GateWaiting workflows of GitHub-enabled projects, with the project, tracked.</summary>
    Task<List<Workflow>> ListActiveWorkflowsAsync(CancellationToken ct);

    /// <summary>The workflow's five most recently completed stage executions, newest first, tracked.</summary>
    Task<List<StageExecution>> ListRecentCompletedExecutionsAsync(Guid workflowId, CancellationToken ct);
}
