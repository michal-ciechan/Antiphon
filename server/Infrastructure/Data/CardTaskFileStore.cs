using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class CardTaskFileStore(AppDbContext db) : ICardTaskFileStore
{
    public Task<Guid?> FindProjectIdAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.Where(b => b.Id == boardId).Select(b => (Guid?)b.ProjectId).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindBoardIdAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.Where(c => c.Id == cardId).Select(c => (Guid?)c.BoardId).FirstOrDefaultAsync(ct);

    public Task<string?> FindProjectPathAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => p.LocalRepositoryPath).FirstOrDefaultAsync(ct);

    public Task<Board?> FindBoardAsync(Guid id, CancellationToken ct) =>
        db.Boards.AsNoTracking().Include(b => b.Project).FirstOrDefaultAsync(b => b.Id == id, ct);

    public Task<Project?> FindProjectAsync(Guid id, CancellationToken ct) =>
        db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<CardFileCardIdentity?> FindCardAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.Id == id)
            .Select(c => new CardFileCardIdentity(c.BoardId, c.CardFileVisibility, c.Identifier, c.Title))
            .FirstOrDefaultAsync(ct);

    public Task<int> CountCardsAsync(Guid boardId, CancellationToken ct) =>
        db.Cards.CountAsync(c => c.BoardId == boardId, ct);

    public Task<List<CardFilePublicCard>> ListPublicCardsAsync(Guid boardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => c.BoardId == boardId
            && (c.CardFileVisibility == CardFileVisibility.Inherit || c.CardFileVisibility == CardFileVisibility.Public))
            .Select(CardFilePublicProjection.Select).ToListAsync(ct);

    public async Task<Board> ReloadBoardForSettingsAsync(Guid boardId, CancellationToken ct)
    {
        var board = await db.Boards.Include(b => b.Project).FirstAsync(b => b.Id == boardId, ct);
        await db.Entry(board).ReloadAsync(ct);
        await db.Entry(board.Project).ReloadAsync(ct);
        return board;
    }

    public Task<List<Board>> ListProjectBoardsAsync(Guid projectId, Guid? boardId, CancellationToken ct) =>
        db.Boards.AsNoTracking().Include(b => b.Project)
            .Where(b => b.ProjectId == projectId && (boardId == null || b.Id == boardId)).ToListAsync(ct);

    public Task<List<CardFileBoardEntry>> ListOwnershipAsync(CancellationToken ct) =>
        db.Boards.AsNoTracking().TagWith("CardFileBoardLookup")
            .Select(b => new CardFileBoardEntry(b.Id, b.ProjectId, b.Name, b.CreatedAt, b.SyncCardFiles,
                b.CardFilesDirectorySlug, b.CardFilesRepositoryPath, b.ArchivedAt,
                b.Project.Name, b.Project.LocalRepositoryPath, b.Project.RepositoryVisibility, b.Project.ArchivedAt))
            .ToListAsync(ct);
}
