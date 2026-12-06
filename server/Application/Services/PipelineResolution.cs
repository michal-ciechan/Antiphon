using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

public sealed record ResolvedPipeline(
    PipelineDefinition Definition, PipelineDefinitionRevision Revision, string Source)
{
    public PipelineResolutionDto ToDto() =>
        new(Definition.Id, Definition.Name, Revision.Id, Revision.RevisionNumber,
            Revision.ContentHash, Source);
}

/// <summary>
/// Resolves the pipeline definition for a card, board or project: the board's, else the project's default, else the
/// built-in standard pipeline. CARD-1729 Phase 9: reads through <see cref="IPipelineResolutionStore"/> (the tracked
/// board with its project, the project default, the untracked definition with its active revision).
/// </summary>
public sealed class PipelineResolution(IPipelineResolutionStore store)
{
    public async Task<ResolvedPipeline> ResolveForCardAsync(Card card, CancellationToken ct)
    {
        var board = await store.FindBoardWithProjectAsync(card.BoardId, ct)
            ?? throw new NotFoundException(nameof(Board), card.BoardId);
        return await ResolveAsync(board.PipelineDefinitionId,
            board.Project.DefaultPipelineDefinitionId, ct)
            ?? throw new ConflictException("The standard pipeline has not been seeded.", "pipeline_definition_missing");
    }

    public async Task<PipelineResolutionDto?> ForBoardAsync(Board board, CancellationToken ct)
    {
        var projectId = board.Project.Id != Guid.Empty
            ? board.Project.DefaultPipelineDefinitionId
            : await store.ReadProjectDefaultPipelineIdAsync(board.ProjectId, ct);
        return (await ResolveAsync(board.PipelineDefinitionId, projectId, ct))?.ToDto();
    }

    public async Task<PipelineResolutionDto?> ForProjectAsync(Project project, CancellationToken ct) =>
        (await ResolveAsync(null, project.DefaultPipelineDefinitionId, ct))?.ToDto();

    private async Task<ResolvedPipeline?> ResolveAsync(Guid? boardId, Guid? projectId, CancellationToken ct)
    {
        var id = boardId ?? projectId ?? PipelineDefinitions.StandardPipelineId;
        var definition = await store.FindDefinitionAsync(id, ct);
        if (definition is null)
        {
            if (boardId is null && projectId is null) return null;
            throw new NotFoundException(nameof(PipelineDefinition), id);
        }
        var revision = definition.ActiveRevision
            ?? throw new ConflictException("Pipeline definition has no active revision.", "pipeline_revision_missing");
        return new ResolvedPipeline(definition, revision,
            boardId is not null ? "board" : projectId is not null ? "project" : "builtin");
    }
}
