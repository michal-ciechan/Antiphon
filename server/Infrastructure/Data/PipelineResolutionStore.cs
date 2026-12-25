using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PipelineResolutionStore(AppDbContext db) : IPipelineResolutionStore
{
    public Task<Board?> FindBoardWithProjectAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.Include(b => b.Project)
            .FirstOrDefaultAsync(b => b.Id == boardId, ct);

    public Task<Guid?> ReadProjectDefaultPipelineIdAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.Where(p => p.Id == projectId)
            .Select(p => p.DefaultPipelineDefinitionId).SingleAsync(ct);

    public Task<PipelineDefinition?> FindDefinitionAsync(Guid definitionId, CancellationToken ct) =>
        db.PipelineDefinitions.AsNoTracking().Include(d => d.ActiveRevision)
            .FirstOrDefaultAsync(d => d.Id == definitionId, ct);
}
