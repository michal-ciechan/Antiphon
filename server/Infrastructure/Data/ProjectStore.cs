using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ProjectStore(AppDbContext db) : IProjectStore
{
    public Task<List<Project>> ListAsync(bool includeArchived, CancellationToken cancellationToken) =>
        db.Projects
            .Where(p => includeArchived || p.ArchivedAt == null)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);

    public Task<Project?> FindSnapshotAsync(Guid id, CancellationToken cancellationToken) =>
        db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    public Task<Project?> FindAsync(Guid id, CancellationToken ct) =>
        db.Projects.FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<PipelineDefinition?> FindPipelineAsync(Guid selected, CancellationToken ct) =>
        db.PipelineDefinitions.FirstOrDefaultAsync(d => d.Id == selected, ct);

    public Task<List<Board>> ListBoardsAsync(Guid id, CancellationToken cancellationToken) =>
        db.Boards.Where(b => b.ProjectId == id).ToListAsync(cancellationToken);

    public Task ReloadAsync(Project project, CancellationToken ct) =>
        db.Entry(project).ReloadAsync(ct);

    public void Add(Project project) =>
        db.Projects.Add(project);
}
