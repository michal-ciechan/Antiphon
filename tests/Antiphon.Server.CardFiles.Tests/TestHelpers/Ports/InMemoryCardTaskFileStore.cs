using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

internal sealed class InMemoryCardTaskFileStore : ICardTaskFileStore
{
    private static readonly Func<Card, CardFilePublicCard> ProjectCard = CardFilePublicProjection.Select.Compile();
    public InMemoryDatabase Database { get; } = new();
    public InMemoryRows<Project> Projects { get; }
    public InMemoryRows<Board> Boards { get; }
    public InMemoryRows<Card> Cards { get; }

    public InMemoryCardTaskFileStore()
    {
        Projects = Database.Table(new InMemoryRows<Project>(p => p.Id), p => p.Id);
        Boards = Database.Table(new InMemoryRows<Board>(b => b.Id), b => b.Id);
        Cards = Database.Table(new InMemoryRows<Card>(c => c.Id), c => c.Id);
    }

    public Task<Guid?> FindProjectIdAsync(Guid boardId, CancellationToken ct) =>
        Task.FromResult(Boards.FirstOrDefault(b => b.Id == boardId)?.ProjectId);

    public Task<Guid?> FindBoardIdAsync(Guid cardId, CancellationToken ct) =>
        Task.FromResult(Cards.FirstOrDefault(c => c.Id == cardId)?.BoardId);

    public Task<string?> FindProjectPathAsync(Guid projectId, CancellationToken ct) =>
        Task.FromResult(Projects.FirstOrDefault(p => p.Id == projectId)?.LocalRepositoryPath);

    public Task<Board?> FindBoardAsync(Guid id, CancellationToken ct)
    {
        var board = Boards.FirstOrDefault(b => b.Id == id);
        return Task.FromResult(board is null ? null : WithProject(board));
    }

    public Task<Project?> FindProjectAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Projects.FirstOrDefault(p => p.Id == id));

    public Task<CardFileCardIdentity?> FindCardAsync(Guid id, CancellationToken ct)
    {
        var card = Cards.FirstOrDefault(c => c.Id == id);
        return Task.FromResult(card is null ? null : new CardFileCardIdentity(
            card.BoardId, card.CardFileVisibility, card.Identifier, card.Title));
    }

    public Task<int> CountCardsAsync(Guid boardId, CancellationToken ct) =>
        Task.FromResult(Cards.Snapshot().Count(c => c.BoardId == boardId));

    public Task<List<CardFilePublicCard>> ListPublicCardsAsync(Guid boardId, CancellationToken ct) =>
        Task.FromResult(Cards.Snapshot().Where(c => c.BoardId == boardId
            && c.CardFileVisibility is CardFileVisibility.Inherit or CardFileVisibility.Public)
            .Select(ProjectCard).ToList());

    // Settings mutations are covered by the database-backed policy tests.
    public Task<Board> ReloadBoardForSettingsAsync(Guid boardId, CancellationToken ct) =>
        throw new NotSupportedException("The sync test store only models set-based board writes.");

    public Task<List<Board>> ListProjectBoardsAsync(Guid projectId, Guid? boardId, CancellationToken ct) =>
        Task.FromResult(Boards.Snapshot().Where(b => b.ProjectId == projectId && (boardId == null || b.Id == boardId))
            .Select(WithProject).ToList());

    public Task<List<CardFileBoardEntry>> ListOwnershipAsync(CancellationToken ct) =>
        Task.FromResult(Boards.Snapshot().Select(WithProject).Select(b => new CardFileBoardEntry(
            b.Id, b.ProjectId, b.Name, b.CreatedAt, b.SyncCardFiles,
            b.CardFilesDirectorySlug, b.CardFilesRepositoryPath, b.ArchivedAt,
            b.Project.Name, b.Project.LocalRepositoryPath, b.Project.RepositoryVisibility, b.Project.ArchivedAt))
            .ToList());

    private Board WithProject(Board board)
    {
        board.Project = Projects.FirstOrDefault(p => p.Id == board.ProjectId)
            ?? throw new InvalidOperationException($"Missing project for board {board.Id}.");
        return board;
    }
}
