using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IBoardStore
{
    Task<IReadOnlyList<BoardSummaryDto>> ListAsync(bool includeArchived, CancellationToken ct);

    Task<IReadOnlyList<BoardColumn>> ListColumnsAsync(Guid id, CancellationToken ct);

    Task<Board?> FindForArchiveAsync(Guid id, CancellationToken ct);

    Task<Board?> LoadGraphAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The board for the summary view, read without tracking: every card of a non-terminal column, the newest
    /// <paramref name="terminalCards"/> of each terminal column (<see cref="NewestFirst"/>), and every column's card count.
    /// </summary>
    Task<BoardSummaryGraph?> LoadSummaryGraphAsync(Guid id, bool includeArchived, int terminalCards, CancellationToken ct);

    /// <summary>One column's cards newest first (<see cref="NewestFirst"/>), a page at a time, and the column's card count.</summary>
    Task<(IReadOnlyList<Card> Cards, int Total)> ListColumnCardsAsync(
        Guid boardId, Guid columnId, bool includeArchived, int skip, int take, CancellationToken ct);

    Task<bool> ExistsAsync(Guid id, CancellationToken ct);

    Task<Board?> FindAsync(Guid id, CancellationToken ct);

    Task<Board?> FindSnapshotAsync(Guid id, CancellationToken ct);

    Task<PipelineDefinition?> FindPipelineAsync(Guid id, CancellationToken ct);

    Task<Project?> FindProjectAsync(Guid id, CancellationToken ct);

    Task ReloadProjectAsync(Project project, CancellationToken ct);

    Task ReloadBoardAsync(Board board, CancellationToken ct);

    Task<bool> NameExistsAsync(Guid projectId, string name, CancellationToken ct);

    void Add(Board board);

    /// <summary>Newest first: the latest completed (else updated) card first; the id settles ties so pages do not overlap.</summary>
    public static IQueryable<Card> NewestFirst(IQueryable<Card> cards) =>
        cards.OrderByDescending(c => c.CompletedAt ?? c.UpdatedAt).ThenByDescending(c => c.UpdatedAt).ThenBy(c => c.Id);
}

/// <summary>The summary view's board (its <see cref="Board.Cards"/> hold only the loaded cards) and every column's card count.</summary>
public sealed record BoardSummaryGraph(Board Board, IReadOnlyDictionary<Guid, int> ColumnCardCounts);
