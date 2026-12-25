using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the four untracked reads behind <c>AwayDigestProjection.ComputeAsync</c>.
/// </summary>
public interface IAwayDigestProjectionStore
{
    /// <summary>Every root task (no parent) that is not specialist work.</summary>
    Task<List<AgentTask>> ListRootTasksAsync(CancellationToken ct);

    /// <summary>Every task whose root is one of <paramref name="rootIds"/>.</summary>
    Task<List<AgentTask>> ListFamilyAsync(List<Guid> rootIds, CancellationToken ct);

    /// <summary>The cards completed in (<paramref name="sinceUtc"/>, <paramref name="untilUtc"/>], projected in SQL.</summary>
    Task<List<AwayDigestCardDto>> ListCompletedCardsAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken ct);

    /// <summary>The moves into Review created in (<paramref name="sinceUtc"/>, <paramref name="untilUtc"/>], with their card.</summary>
    Task<List<CardRevision>> ListReviewMovesAsync(DateTime sinceUtc, DateTime untilUtc, CancellationToken ct);
}
