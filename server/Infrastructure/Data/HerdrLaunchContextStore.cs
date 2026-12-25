using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HerdrLaunchContextStore(AppDbContext db) : IHerdrLaunchContextStore
{
    public Task<Project?> FindCardProjectAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.Id == cardId)
            .Select(c => c.Board.Project)
            .FirstOrDefaultAsync(ct);

    public Task<Project?> FindBoardProjectAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.AsNoTracking()
            .Where(b => b.Id == boardId)
            .Select(b => b.Project)
            .FirstOrDefaultAsync(ct);

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);
}
