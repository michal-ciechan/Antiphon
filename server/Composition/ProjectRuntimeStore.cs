using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Composition;

internal sealed class ProjectRuntimeStore(
    AppDbContext db,
    SessionStateStore? states = null,
    PipelineResolution? pipelines = null,
    ILogger<ProjectRuntimeStore>? logger = null) : IProjectRuntimeStore
{
    public Task<ProjectImpactCounts> MeasureAsync(Guid id, CancellationToken ct) =>
        ProjectCascade.MeasureAsync(new ProjectCascadeStore(db), id, ct);

    public async Task DeleteCascadeAsync(Guid id, DateTime now, CancellationToken cancellationToken)
    {
        var boardIds = await db.Boards
            .Where(b => b.ProjectId == id)
            .Select(b => b.Id)
            .ToListAsync(cancellationToken);

        // One transaction: the cascade is a dozen separate statements, and a project half-deleted
        // is worse than one not deleted at all. The session-state fence stays across that commit.
        int boardRevoked = 0, projectRevoked = 0;
        await SessionStateDeletion.RunAsync(new SessionStateDeletionStore(db), new EfUnitOfWork(db), states, boardIds, async ct =>
        {
            var cascade = new ProjectCascadeStore(db);
            boardRevoked = await ProjectCascade.DeleteBoardsAsync(cascade, boardIds, now, ct);
            projectRevoked = await ProjectCascade.DeleteProjectEvidenceAsync(cascade, id, now, ct);
            await db.Projects.Where(p => p.Id == id).ExecuteDeleteAsync(ct);
        }, cancellationToken);
        // CARD-2633: RunAsync has committed; a delete that rolled back threw above and logs nothing.
        CascadeRevokeLog.Warn(logger, "project", id, boardRevoked, "board-deleted");
        CascadeRevokeLog.Warn(logger, "project", id, projectRevoked, "project-deleted");
    }

    public Task EnsureArchiveableAsync(Project project, CancellationToken ct) =>
        EntityArchive.EnsureProjectArchiveableAsync(new EntityArchiveStore(db), project.Id, project.Name, ct);

    public Task<PipelineResolutionDto?> ResolvePipelineAsync(Project project, CancellationToken ct) =>
        (pipelines ?? new PipelineResolution(new PipelineResolutionStore(db))).ForProjectAsync(project, ct);

    public Task<IReadOnlyList<string>> MissingKeyWarningsAsync(
        Guid id, IReadOnlyDictionary<string, ProviderEndpointDto> endpoints, CancellationToken ct) =>
        ProviderEndpointSettings.MissingKeyWarningsAsync(new ProviderEndpointSettingsStore(db), id, endpoints, ct);
}
