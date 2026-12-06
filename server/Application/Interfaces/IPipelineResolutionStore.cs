using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the board, project and definition reads behind <c>PipelineResolution</c>.</summary>
public interface IPipelineResolutionStore
{
    /// <summary>The board with its project, tracked; null when it is gone.</summary>
    Task<Board?> FindBoardWithProjectAsync(Guid boardId, CancellationToken ct);

    /// <summary>The project's default pipeline definition id (the project must exist).</summary>
    Task<Guid?> ReadProjectDefaultPipelineIdAsync(Guid projectId, CancellationToken ct);

    /// <summary>The definition with its active revision, untracked; null when it is gone.</summary>
    Task<PipelineDefinition?> FindDefinitionAsync(Guid definitionId, CancellationToken ct);
}
