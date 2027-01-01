using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BoardStore(AppDbContext db) : IBoardStore
{
    public async Task<IReadOnlyList<BoardSummaryDto>> ListAsync(bool includeArchived, CancellationToken ct)
    {
        return await db.Boards
            .AsNoTracking()
            .Include(b => b.Project)
            .Include(b => b.Cards)
            .Where(b => includeArchived
                || (b.ArchivedAt == null && b.Project.ArchivedAt == null))
            .OrderBy(b => b.Project.Name)
            .ThenBy(b => b.Name)
            .Select(b => new BoardSummaryDto(
                b.Id,
                b.ProjectId,
                b.Project.Name,
                b.Name,
                b.Description,
                b.TrackerKind,
                b.MaxConcurrentSessions,
                // Archived cards are off the board, so they are not what "this board has N cards"
                // means to a reader of the list.
                b.Cards.Count(c => c.ArchivedAt == null),
                b.CreatedAt,
                b.UpdatedAt,
                b.ArchivedAt,
                b.ArchivedReason,
                b.ArchivedBy) { SyncCardFiles = b.SyncCardFiles })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<BoardColumn>> ListColumnsAsync(Guid id, CancellationToken ct) =>
        await db.BoardColumns
            .AsNoTracking()
            .Where(c => c.BoardId == id)
            .OrderBy(c => c.ColumnOrder)
            .ToListAsync(ct);

    public Task<Board?> FindForArchiveAsync(Guid id, CancellationToken ct) =>
        db.Boards
            .Include(b => b.Project)
            .Include(b => b.Cards)
            .FirstOrDefaultAsync(b => b.Id == id, ct);

    public Task<Board?> LoadGraphAsync(Guid id, CancellationToken ct) =>
        db.Boards
            .Include(b => b.Project)
            .Include(b => b.Columns)
            .Include(b => b.Cards)
                .ThenInclude(c => c.AgentSessions)
            .Include(b => b.Cards)
                .ThenInclude(c => c.AssignedAgent)
            .Include(b => b.Cards)
                .ThenInclude(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(b => b.Cards)
                .ThenInclude(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(b => b.Id == id, ct);

    public async Task<BoardSummaryGraph?> LoadSummaryGraphAsync(Guid id, bool includeArchived, int terminalCards, CancellationToken ct)
    {
        // CARD-2931 review round 2: one snapshot, so a card finishing between the reads is neither counted twice nor missed.
        await using var snapshot = await new EfUnitOfWork(db).BeginAsync(ct, IsolationLevel.RepeatableRead);
        var board = await db.Boards
            .AsNoTracking()
            .Include(b => b.Project)
            .Include(b => b.Columns)
            .AsSplitQuery()
            .FirstOrDefaultAsync(b => b.Id == id, ct);
        if (board is null) return null;

        var cards = BoardCards(id, includeArchived);
        var columnFacts = await ColumnFacts(id, includeArchived, null).ToListAsync(ct);
        var counts = columnFacts.ToDictionary(x => x.ColumnId, x => x.Count);
        var terminal = board.Columns.Where(c => c.IsTerminal).Select(c => c.Id).ToList();
        var loaded = await WithCardGraph(cards.Where(c => !terminal.Contains(c.BoardColumnId))).ToListAsync(ct);
        var olderBefore = new Dictionary<Guid, ColumnCursor>();
        var olderVersion = new Dictionary<Guid, string>();
        foreach (var columnId in terminal)
        {
            // One card past the cap says whether older cards are left, from the cards themselves rather than the count.
            var column = cards.Where(c => c.BoardColumnId == columnId);
            var newest = await WithCardGraph(IBoardStore.NewestFirst(column).Take(terminalCards == int.MaxValue ? terminalCards : terminalCards + 1))
                .ToListAsync(ct);
            var more = newest.Count > terminalCards;
            if (more)
                newest.RemoveAt(newest.Count - 1);
            loaded.AddRange(newest);
            if (!more || newest.Count == 0)
                continue;
            // The query's order is the cursor's order, so the last card sent is where the older cards start.
            olderBefore[columnId] = ColumnCursor.Of(newest[^1]);
            var facts = columnFacts.Single(x => x.ColumnId == columnId);
            olderVersion[columnId] = IBoardStore.ColumnVersion(facts.Count, facts.Fingerprint);
        }
        board.Cards = loaded;
        await snapshot.CommitAsync(ct);
        return new BoardSummaryGraph(board, counts, olderBefore, olderVersion);
    }

    public async Task<ColumnCardsPage> ListColumnCardsAsync(
        Guid boardId, Guid columnId, bool includeArchived, ColumnCursor? before, int take, CancellationToken ct)
    {
        await using var snapshot = await new EfUnitOfWork(db).BeginAsync(ct, IsolationLevel.RepeatableRead);
        var cards = BoardCards(boardId, includeArchived).Where(c => c.BoardColumnId == columnId);
        var facts = await ColumnFacts(boardId, includeArchived, columnId).SingleOrDefaultAsync(ct);
        var total = facts?.Count ?? 0;
        var version = IBoardStore.ColumnVersion(total, facts?.Fingerprint);
        var older = before is null ? cards : IBoardStore.OlderThan(cards, before);
        var page = await WithCardGraph(IBoardStore.NewestFirst(older).Take(take + 1)).ToListAsync(ct);
        var more = page.Count > take;
        if (more)
            page.RemoveAt(page.Count - 1);
        await snapshot.CommitAsync(ct);
        return new ColumnCardsPage(page, total, version, more && page.Count > 0 ? ColumnCursor.Of(page[^1]) : null);
    }

    /// <summary>One column's card count and member fingerprint (<see cref="IBoardStore.ColumnVersion"/>).</summary>
    private sealed class ColumnFactRow
    {
        public Guid ColumnId { get; set; }
        public int Count { get; set; }
        public string Fingerprint { get; set; } = "";
    }

    // CARD-2931 review round 3: the count and the fingerprint of the same members in one statement per board (or column): the
    // sum of each card's 64-bit uuid hash seeded with its sort time in microseconds (the page order's CompletedAt, else
    // CreatedAt). The (id, sort time) set fixes both membership and order, so an order-free sum needs no sort: measured on one
    // Done column, 2.2 ms at 5,000 cards, 9.1 ms at 20,000, 22.9 ms at 50,000 (an md5 over the id-sorted list took 6.0, 24.7
    // and 70.4 ms, spilling to disk at 50,000).
    private IQueryable<ColumnFactRow> ColumnFacts(Guid boardId, bool includeArchived, Guid? columnId) =>
        db.Database.SqlQuery<ColumnFactRow>($"""
            SELECT c."BoardColumnId" AS "ColumnId", count(*)::int AS "Count",
                   sum(uuid_hash_extended(c."Id", (extract(epoch FROM COALESCE(c."CompletedAt", c."CreatedAt")) * 1000000)::bigint)::numeric)::text
                       AS "Fingerprint"
            FROM "Cards" AS c
            WHERE c."BoardId" = {boardId} AND ({includeArchived} OR c."ArchivedAt" IS NULL)
              AND ({columnId}::uuid IS NULL OR c."BoardColumnId" = {columnId})
            GROUP BY c."BoardColumnId"
            """);

    private IQueryable<Card> BoardCards(Guid boardId, bool includeArchived) =>
        db.Cards.AsNoTracking().Where(c => c.BoardId == boardId && (includeArchived || c.ArchivedAt == null));

    // The navigations ToCardDto reads, as separate queries: one joined query multiplies every card by its sessions.
    private static IQueryable<Card> WithCardGraph(IQueryable<Card> cards) =>
        cards
            .Include(c => c.AgentSessions)
            .Include(c => c.AssignedAgent)
            .Include(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(c => c.ExternalIssueRef)
            .AsSplitQuery();

    public Task<bool> ExistsAsync(Guid id, CancellationToken ct) =>
        db.Boards.AsNoTracking().AnyAsync(b => b.Id == id, ct);

    public Task<Board?> FindAsync(Guid id, CancellationToken ct) =>
        db.Boards.FirstOrDefaultAsync(b => b.Id == id, ct);

    public Task<Board?> FindSnapshotAsync(Guid id, CancellationToken ct) =>
        db.Boards.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);

    public Task<PipelineDefinition?> FindPipelineAsync(Guid id, CancellationToken ct) =>
        db.PipelineDefinitions.FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task<Project?> FindProjectAsync(Guid id, CancellationToken ct) =>
        db.Projects.FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task ReloadProjectAsync(Project project, CancellationToken ct) => db.Entry(project).ReloadAsync(ct);

    public Task ReloadBoardAsync(Board board, CancellationToken ct) => db.Entry(board).ReloadAsync(ct);

    public Task<bool> NameExistsAsync(Guid projectId, string name, CancellationToken ct) =>
        db.Boards.AnyAsync(b => b.ProjectId == projectId && b.Name == name, ct);

    public void Add(Board board) => db.Boards.Add(board);
}
