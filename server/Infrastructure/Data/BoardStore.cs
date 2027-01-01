using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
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
        var board = await db.Boards
            .AsNoTracking()
            .Include(b => b.Project)
            .Include(b => b.Columns)
            .AsSplitQuery()
            .FirstOrDefaultAsync(b => b.Id == id, ct);
        if (board is null) return null;

        var cards = BoardCards(id, includeArchived);
        var counts = await cards
            .GroupBy(c => c.BoardColumnId)
            .Select(g => new { ColumnId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ColumnId, x => x.Count, ct);
        var terminal = board.Columns.Where(c => c.IsTerminal).Select(c => c.Id).ToList();
        var loaded = await WithCardGraph(cards.Where(c => !terminal.Contains(c.BoardColumnId))).ToListAsync(ct);
        var olderBefore = new Dictionary<Guid, ColumnCursor>();
        foreach (var columnId in terminal)
        {
            var newest = await WithCardGraph(IBoardStore.NewestFirst(cards.Where(c => c.BoardColumnId == columnId)).Take(terminalCards))
                .ToListAsync(ct);
            loaded.AddRange(newest);
            // The query's order is the cursor's order, so the last card read is where the older cards start.
            if (newest.Count > 0 && counts.GetValueOrDefault(columnId) > newest.Count)
                olderBefore[columnId] = ColumnCursor.Of(newest[^1]);
        }
        board.Cards = loaded;
        return new BoardSummaryGraph(board, counts, olderBefore);
    }

    public async Task<(IReadOnlyList<Card> Cards, int Total)> ListColumnCardsAsync(
        Guid boardId, Guid columnId, bool includeArchived, ColumnCursor? before, int take, CancellationToken ct)
    {
        var cards = BoardCards(boardId, includeArchived).Where(c => c.BoardColumnId == columnId);
        var total = await cards.CountAsync(ct);
        var older = before is null ? cards : IBoardStore.OlderThan(cards, before);
        var page = await WithCardGraph(IBoardStore.NewestFirst(older).Take(take)).ToListAsync(ct);
        return (page, total);
    }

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
