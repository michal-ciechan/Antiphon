using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IBoardWorkflowStore"/> over the scoped <see cref="AppDbContext"/>. The context's
/// tracking is the store's unit of work: identity resolution, relationship fix-up and changed-property saves are EF's.
/// </summary>
public sealed class BoardWorkflowStore(AppDbContext db) : IBoardWorkflowStore
{
    public Task<Board?> FindBoardAsync(Guid boardId, CancellationToken ct) =>
        db.Boards
            .Include(b => b.Project)
            .Include(b => b.WorkflowDefinitions)
            .FirstOrDefaultAsync(b => b.Id == boardId, ct);

    public async Task<IReadOnlyList<BoardWorkflowDefinition>> DefinitionsAsync(Guid boardId, CancellationToken ct) =>
        await db.BoardWorkflowDefinitions
            .Where(d => d.BoardId == boardId)
            .OrderBy(d => d.Version)
            .ToListAsync(ct);

    public void AddDefinition(BoardWorkflowDefinition definition) => db.BoardWorkflowDefinitions.Add(definition);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
