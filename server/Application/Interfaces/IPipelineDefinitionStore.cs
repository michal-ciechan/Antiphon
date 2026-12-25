using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IPipelineDefinitionStore
{
    Task<IReadOnlyList<PipelineDefinition>> ListAsync(bool includeArchived, CancellationToken ct);

    Task<PipelineDefinition?> FindAsync(Guid id, CancellationToken ct);

    Task<bool> NameExistsAsync(string name, CancellationToken ct);

    Task<int> LatestRevisionNumberAsync(Guid id, CancellationToken ct);

    void AddDefinition(PipelineDefinition definition);

    void AddRevision(PipelineDefinitionRevision revision);
}
