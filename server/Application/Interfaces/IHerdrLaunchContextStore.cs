using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the project reads behind <c>HerdrLaunchContextResolver</c>, untracked.
/// </summary>
public interface IHerdrLaunchContextStore
{
    /// <summary>The project of the card's board, or null when the card is missing.</summary>
    Task<Project?> FindCardProjectAsync(Guid cardId, CancellationToken ct);

    /// <summary>The board's project, or null when the board is missing.</summary>
    Task<Project?> FindBoardProjectAsync(Guid boardId, CancellationToken ct);

    /// <summary>The project, or null.</summary>
    Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct);
}
