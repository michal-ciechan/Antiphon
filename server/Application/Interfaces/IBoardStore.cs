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

    /// <summary>
    /// One column's cards newest first (<see cref="NewestFirst"/>), a page at a time: the cards strictly older than
    /// <paramref name="before"/> (from the start when null), and the column's card count.
    /// </summary>
    Task<(IReadOnlyList<Card> Cards, int Total)> ListColumnCardsAsync(
        Guid boardId, Guid columnId, bool includeArchived, ColumnCursor? before, int take, CancellationToken ct);

    Task<bool> ExistsAsync(Guid id, CancellationToken ct);

    Task<Board?> FindAsync(Guid id, CancellationToken ct);

    Task<Board?> FindSnapshotAsync(Guid id, CancellationToken ct);

    Task<PipelineDefinition?> FindPipelineAsync(Guid id, CancellationToken ct);

    Task<Project?> FindProjectAsync(Guid id, CancellationToken ct);

    Task ReloadProjectAsync(Project project, CancellationToken ct);

    Task ReloadBoardAsync(Board board, CancellationToken ct);

    Task<bool> NameExistsAsync(Guid projectId, string name, CancellationToken ct);

    void Add(Board board);

    /// <summary>Newest first: the latest completed (else updated) card first; the id settles ties. The order is exactly
    /// <see cref="ColumnCursor"/>'s, so "older than a cursor" never skips nor repeats a card.</summary>
    public static IQueryable<Card> NewestFirst(IQueryable<Card> cards) =>
        cards.OrderByDescending(c => c.CompletedAt ?? c.UpdatedAt).ThenByDescending(c => c.Id);

    /// <summary>The cards after <paramref name="before"/> in <see cref="NewestFirst"/> order.</summary>
    public static IQueryable<Card> OlderThan(IQueryable<Card> cards, ColumnCursor before) =>
        cards.Where(c => (c.CompletedAt ?? c.UpdatedAt) < before.At
            || ((c.CompletedAt ?? c.UpdatedAt) == before.At && c.Id.CompareTo(before.Id) < 0));
}

/// <summary>
/// CARD-2931: a place in a column's <see cref="IBoardStore.NewestFirst"/> order, a card's finish (else update) time and id.
/// Pages ask for the cards older than the last card they have, so a card finishing or reopening meanwhile never shifts a
/// page: nothing is skipped and nothing comes twice. On the wire it is one opaque token, <c>{ticks}_{id:N}</c>.
/// </summary>
public sealed record ColumnCursor(DateTime At, Guid Id)
{
    public static ColumnCursor Of(Card card) => new(card.CompletedAt ?? card.UpdatedAt, card.Id);

    public string Token => $"{DateTime.SpecifyKind(At, DateTimeKind.Utc).Ticks}_{Id:N}";

    public static bool TryParse(string? token, out ColumnCursor? cursor)
    {
        cursor = null;
        var parts = token?.Split('_');
        if (parts is not { Length: 2 } || !long.TryParse(parts[0], out var ticks)
            || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks || !Guid.TryParseExact(parts[1], "N", out var id))
            return false;
        cursor = new ColumnCursor(new DateTime(ticks, DateTimeKind.Utc), id);
        return true;
    }
}

/// <summary>
/// The summary view's board (its <see cref="Board.Cards"/> hold only the loaded cards), every column's card count, and for
/// each terminal column with cards left out, the cursor of its last sent card, where "Show older" goes on.
/// </summary>
public sealed record BoardSummaryGraph(Board Board, IReadOnlyDictionary<Guid, int> ColumnCardCounts,
    IReadOnlyDictionary<Guid, ColumnCursor> OlderBefore);
