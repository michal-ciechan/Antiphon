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
    /// CARD-2931 review round 2: one snapshot (repeatable read), so the counts, the cards and whether more are left agree.
    /// </summary>
    Task<BoardSummaryGraph?> LoadSummaryGraphAsync(Guid id, bool includeArchived, int terminalCards, CancellationToken ct);

    /// <summary>
    /// One column's cards newest first (<see cref="NewestFirst"/>), a page at a time: the cards strictly older than
    /// <paramref name="before"/> (from the start when null), the column's card count and version, and the next page's cursor
    /// when cards are left, all from one snapshot.
    /// </summary>
    Task<ColumnCardsPage> ListColumnCardsAsync(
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

    /// <summary>Newest first: the latest completed (else created) card first; the id settles ties. The order is exactly
    /// <see cref="ColumnCursor"/>'s, so "older than a cursor" never skips nor repeats a card. CARD-2931 review round 2: the
    /// creation time, not the update time, for a card without a completion time, so editing a card never moves it.</summary>
    public static IQueryable<Card> NewestFirst(IQueryable<Card> cards) =>
        cards.OrderByDescending(c => c.CompletedAt ?? c.CreatedAt).ThenByDescending(c => c.Id);

    /// <summary>The cards after <paramref name="before"/> in <see cref="NewestFirst"/> order.</summary>
    public static IQueryable<Card> OlderThan(IQueryable<Card> cards, ColumnCursor before) =>
        cards.Where(c => (c.CompletedAt ?? c.CreatedAt) < before.At
            || ((c.CompletedAt ?? c.CreatedAt) == before.At && c.Id.CompareTo(before.Id) < 0));

    /// <summary>
    /// CARD-2931 review round 3: a column's membership version, its card count and a fingerprint of its members (the sum of
    /// 64-bit hashes of each card id seeded with its sort time, computed in the statement that counts them). Any card joining, leaving
    /// (moved, archived, restored) or moving in the order changes it, whatever the time stamps say, so a "Show older" page
    /// read under another version than the summary's belongs to a different column than the one shown. (Round 2 used the
    /// newest update time, which a sync writing an older time stamp could leave equal while the members changed.)
    /// </summary>
    public static string ColumnVersion(int count, string? fingerprint) => $"{count}_{fingerprint ?? "empty"}";
}

/// <summary>One "Show older" page: its cards, the column's count and version, and the next page's cursor (null when none is left).</summary>
public sealed record ColumnCardsPage(IReadOnlyList<Card> Cards, int Total, string Version, ColumnCursor? Next);

/// <summary>
/// CARD-2931: a place in a column's <see cref="IBoardStore.NewestFirst"/> order, a card's finish (else update) time and id.
/// Pages ask for the cards older than the last card they have, so a card finishing or reopening meanwhile never shifts a
/// page: nothing is skipped and nothing comes twice. On the wire it is one opaque token, <c>{ticks}_{id:N}</c>.
/// </summary>
public sealed record ColumnCursor(DateTime At, Guid Id)
{
    public static ColumnCursor Of(Card card) => new(card.CompletedAt ?? card.CreatedAt, card.Id);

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
/// each terminal column with cards left out, the cursor of its last sent card, where "Show older" goes on, and the column's
/// version (<see cref="IBoardStore.ColumnVersion"/>) that "Show older" pages must match.
/// </summary>
public sealed record BoardSummaryGraph(Board Board, IReadOnlyDictionary<Guid, int> ColumnCardCounts,
    IReadOnlyDictionary<Guid, ColumnCursor> OlderBefore, IReadOnlyDictionary<Guid, string> OlderVersion);
