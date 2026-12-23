using Antiphon.Resilience;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Resilience;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class BoardStore(AppDbContext db, DatabaseResilienceExecutor? reads = null) : IBoardStore
{
    public Task<IReadOnlyList<BoardSummaryDto>> ListAsync(bool includeArchived, CancellationToken ct)
    {
        if (reads is null || db.Database.CurrentTransaction is not null)
            return QueryAsync(db, ct);
        return reads.ExecuteReadAsync(ResilienceOperations.BoardsList, QueryAsync, ct);

        async Task<IReadOnlyList<BoardSummaryDto>> QueryAsync(AppDbContext context, CancellationToken token) =>
            await context.Boards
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
                .ToListAsync(token);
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
