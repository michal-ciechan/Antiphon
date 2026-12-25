namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>CardSiblingInspectionService</c>, on the scoped context. Every read is
/// untracked; <see cref="Inventory"/> is the sibling inventory's store over the same context.
/// </summary>
public interface ICardSiblingInspectionStore
{
    /// <summary>The project's base branch, or null when the project is missing.</summary>
    Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct);

    /// <summary>The card's identifier, or null when the card is missing.</summary>
    Task<string?> FindCardIdentifierAsync(Guid? cardId, CancellationToken ct);

    ICardSiblingInventoryStore Inventory { get; }
}
