using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PipelineDefinitionStore(AppDbContext db) : IPipelineDefinitionStore
{
    public async Task<IReadOnlyList<PipelineDefinition>> ListAsync(bool includeArchived, CancellationToken ct) =>
        await db.PipelineDefinitions.AsNoTracking()
            .Include(d => d.ActiveRevision)
            .Where(d => includeArchived || d.ArchivedAt == null)
            .OrderBy(d => d.Name).ToListAsync(ct);

    public Task<PipelineDefinition?> FindAsync(Guid id, CancellationToken ct) =>
        db.PipelineDefinitions.Include(d => d.ActiveRevision)
            .FirstOrDefaultAsync(d => d.Id == id, ct);

    public Task<bool> NameExistsAsync(string name, CancellationToken ct) =>
        db.PipelineDefinitions.AnyAsync(d => d.Name.ToLower() == name.ToLower(), ct);

    public async Task<int> LatestRevisionNumberAsync(Guid id, CancellationToken ct) =>
        await db.PipelineDefinitionRevisions
            .Where(r => r.DefinitionId == id).MaxAsync(r => (int?)r.RevisionNumber, ct) ?? 0;

    public void AddDefinition(PipelineDefinition definition) => db.PipelineDefinitions.Add(definition);

    public void AddRevision(PipelineDefinitionRevision revision) => db.PipelineDefinitionRevisions.Add(revision);
}
