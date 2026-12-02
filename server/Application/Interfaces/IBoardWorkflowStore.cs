using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the board and workflow-definition rows <c>WorkflowDefinitionLoader</c> versions. The store
/// behaves as one unit of work: a board or definition it returns is its own instance, a second read of the same row
/// returns that instance unchanged (a fresh read only adds rows it has not seen, and links them to the loaded board),
/// and <see cref="SaveAsync"/> commits the properties changed since the read plus any added definition.
/// </summary>
public interface IBoardWorkflowStore
{
    /// <summary>The board with its project and workflow definitions, or null.</summary>
    Task<Board?> FindBoardAsync(Guid boardId, CancellationToken ct);

    /// <summary>The board's workflow definitions read afresh, by version.</summary>
    Task<IReadOnlyList<BoardWorkflowDefinition>> DefinitionsAsync(Guid boardId, CancellationToken ct);

    /// <summary>Adds a definition for the next <see cref="SaveAsync"/>. (BoardId, Version) is unique.</summary>
    void AddDefinition(BoardWorkflowDefinition definition);

    Task SaveAsync(CancellationToken ct);
}
