using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Composition;

internal sealed class BoardRuntimeStore(
    AppDbContext db,
    SessionStateStore? states = null,
    PipelineResolution? pipelines = null,
    ILogger<BoardRuntimeStore>? logger = null) : IBoardRuntimeStore
{
    public async Task<bool> DeleteCascadeAsync(Board board, DateTime now, CancellationToken ct)
    {
        var projectIsEmpty = false;
        int boardRevoked = 0, projectRevoked = 0;
        await SessionStateDeletion.RunAsync(new SessionStateDeletionStore(db), new EfUnitOfWork(db), states, [board.Id], async cancellationToken =>
        {
            boardRevoked = await ProjectCascade.DeleteBoardsAsync(new ProjectCascadeStore(db), [board.Id], now, cancellationToken);
            projectIsEmpty = !await db.Boards.AnyAsync(b => b.ProjectId == board.ProjectId, cancellationToken)
                && !await db.Workflows.AnyAsync(w => w.ProjectId == board.ProjectId, cancellationToken);
            if (projectIsEmpty)
            {
                projectRevoked = await ProjectCascade.DeleteProjectEvidenceAsync(new ProjectCascadeStore(db), board.ProjectId, now, cancellationToken);
                await db.Projects.Where(p => p.Id == board.ProjectId).ExecuteDeleteAsync(cancellationToken);
            }
        }, ct);
        // CARD-2633: RunAsync has committed; a delete that rolled back threw above and logs nothing.
        CascadeRevokeLog.Warn(logger, "board", board.Id, boardRevoked, "board-deleted");
        CascadeRevokeLog.Warn(logger, "project", board.ProjectId, projectRevoked, "project-deleted");
        return projectIsEmpty;
    }

    public Task EnsureArchiveableAsync(Board board, CancellationToken ct) =>
        EntityArchive.EnsureBoardArchiveableAsync(new EntityArchiveStore(db), board.Id, board.Name, ct);

    public Task<PipelineResolutionDto?> ResolvePipelineAsync(Board board, CancellationToken ct) =>
        (pipelines ?? new PipelineResolution(new PipelineResolutionStore(db))).ForBoardAsync(board, ct);

    public Task<Dictionary<Guid, List<CardBlockerSummaryDto>>> LoadBlockersAsync(IReadOnlyList<Guid> cardIds, CancellationToken ct) =>
        CardBlockerSummaries.LoadAsync(db, cardIds, ct);

    public Task<BoardDetailDto> AttachSessionContextAsync(
        BoardDetailDto detail, ContextWindowSettings settings, ILogger? logger, CancellationToken ct) =>
        SessionContextUsage.AttachToBoardAsync(new SessionContextUsageStore(db), detail, settings, logger, ct);
}
