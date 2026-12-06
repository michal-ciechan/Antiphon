using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A pinned card's identifier and its board's name.</summary>
public sealed record PinnedCardLabel(Guid Id, string Identifier, string Board);

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked hold and pin reads behind <c>OrchestratorInstructionsSnapshotBuilder</c>.
/// </summary>
public interface IOrchestratorInstructionsSnapshotStore
{
    /// <summary>
    /// Holds not cleared whose disable has no end or ends after <paramref name="now"/>, newest hit first, then by alias.
    /// </summary>
    Task<List<ModelAvailabilityHold>> ListActiveHoldsAsync(DateTime now, CancellationToken ct);

    /// <summary>Pins not cleared whose window has no end or ends after <paramref name="now"/>.</summary>
    Task<List<RoutingPin>> ListActivePinsAsync(DateTime now, CancellationToken ct);

    /// <summary>The identifiers and board names of <paramref name="cardIds"/>.</summary>
    Task<List<PinnedCardLabel>> ListCardLabelsAsync(Guid[] cardIds, CancellationToken ct);
}
