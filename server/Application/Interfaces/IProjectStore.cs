using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IProjectStore
{
    Task<List<Project>> ListAsync(bool includeArchived, CancellationToken cancellationToken);
    Task<Project?> FindSnapshotAsync(Guid id, CancellationToken cancellationToken);
    Task<Project?> FindAsync(Guid id, CancellationToken ct);
    Task<PipelineDefinition?> FindPipelineAsync(Guid selected, CancellationToken ct);
    Task<List<Board>> ListBoardsAsync(Guid id, CancellationToken cancellationToken);
    Task ReloadAsync(Project project, CancellationToken ct);
    void Add(Project project);
}

public interface IProjectRuntimeStore
{
    Task<ProjectImpactCounts> MeasureAsync(Guid id, CancellationToken ct);
    /// <summary>CARD-2315: <paramref name="now"/> stamps the revocation of every live capability scoped to the project or its boards.</summary>
    Task DeleteCascadeAsync(Guid id, DateTime now, CancellationToken ct);
    Task EnsureArchiveableAsync(Project project, CancellationToken ct);
    Task<PipelineResolutionDto?> ResolvePipelineAsync(Project project, CancellationToken ct);
    Task<IReadOnlyList<string>> MissingKeyWarningsAsync(
        Guid id, IReadOnlyDictionary<string, ProviderEndpointDto> endpoints, CancellationToken ct);
}
