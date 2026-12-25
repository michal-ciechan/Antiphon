using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Interfaces;

public interface IBoardRuntimeStore
{
    /// <summary>CARD-2315: <paramref name="now"/> stamps the revocation of every live capability scoped to the deleted board or project.</summary>
    Task<bool> DeleteCascadeAsync(Board board, DateTime now, CancellationToken ct);

    Task EnsureArchiveableAsync(Board board, CancellationToken ct);

    Task<PipelineResolutionDto?> ResolvePipelineAsync(Board board, CancellationToken ct);

    Task<Dictionary<Guid, List<CardBlockerSummaryDto>>> LoadBlockersAsync(IReadOnlyList<Guid> cardIds, CancellationToken ct);

    Task<BoardDetailDto> AttachSessionContextAsync(
        BoardDetailDto detail, ContextWindowSettings settings, ILogger? logger, CancellationToken ct);
}
