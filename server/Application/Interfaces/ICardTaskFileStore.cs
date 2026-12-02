using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ICardTaskFileStore
{
    Task<Guid?> FindProjectIdAsync(Guid boardId, CancellationToken ct);
    Task<Guid?> FindBoardIdAsync(Guid cardId, CancellationToken ct);
    Task<string?> FindProjectPathAsync(Guid projectId, CancellationToken ct);
    Task<Board?> FindBoardAsync(Guid id, CancellationToken ct);
    Task<Project?> FindProjectAsync(Guid id, CancellationToken ct);
    Task<CardFileCardIdentity?> FindCardAsync(Guid id, CancellationToken ct);
    Task<int> CountCardsAsync(Guid boardId, CancellationToken ct);
    Task<List<CardFilePublicCard>> ListPublicCardsAsync(Guid boardId, CancellationToken ct);
    Task<Board> ReloadBoardForSettingsAsync(Guid boardId, CancellationToken ct);
    Task<List<Board>> ListProjectBoardsAsync(Guid projectId, Guid? boardId, CancellationToken ct);
    Task<List<CardFileBoardEntry>> ListOwnershipAsync(CancellationToken ct);
}

public sealed record CardFileCardIdentity(Guid BoardId, CardFileVisibility CardFileVisibility, string Identifier, string Title);

public sealed record CardFileBoardEntry(Guid Id, Guid ProjectId, string Name, DateTime CreatedAt, bool SyncCardFiles,
    string? CardFilesDirectorySlug, string? CardFilesRepositoryPath, DateTime? ArchivedAt,
    string ProjectName, string? LocalRepositoryPath, RepositoryVisibility RepositoryVisibility, DateTime? ProjectArchivedAt)
{
    // Callers may build a prospective Board. Keep cached ownership immutable.
    internal Board ToBoard() => new()
    {
        Id = Id, ProjectId = ProjectId, Name = Name, CreatedAt = CreatedAt, SyncCardFiles = SyncCardFiles,
        CardFilesDirectorySlug = CardFilesDirectorySlug, CardFilesRepositoryPath = CardFilesRepositoryPath,
        ArchivedAt = ArchivedAt,
        Project = new Project { Id = ProjectId, Name = ProjectName, LocalRepositoryPath = LocalRepositoryPath,
            RepositoryVisibility = RepositoryVisibility, ArchivedAt = ProjectArchivedAt }
    };
}
