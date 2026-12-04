using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IBoardStore
{
    Task<IReadOnlyList<BoardSummaryDto>> ListAsync(bool includeArchived, CancellationToken ct);

    Task<IReadOnlyList<BoardColumn>> ListColumnsAsync(Guid id, CancellationToken ct);

    Task<Board?> FindForArchiveAsync(Guid id, CancellationToken ct);

    Task<Board?> LoadGraphAsync(Guid id, CancellationToken ct);

    Task<bool> ExistsAsync(Guid id, CancellationToken ct);

    Task<Board?> FindAsync(Guid id, CancellationToken ct);

    Task<Board?> FindSnapshotAsync(Guid id, CancellationToken ct);

    Task<PipelineDefinition?> FindPipelineAsync(Guid id, CancellationToken ct);

    Task<Project?> FindProjectAsync(Guid id, CancellationToken ct);

    Task ReloadProjectAsync(Project project, CancellationToken ct);

    Task ReloadBoardAsync(Board board, CancellationToken ct);

    Task<bool> NameExistsAsync(Guid projectId, string name, CancellationToken ct);

    void Add(Board board);
}
