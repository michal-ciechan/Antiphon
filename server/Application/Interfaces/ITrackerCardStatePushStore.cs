using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the card read behind <c>TrackerCardStatePushService</c>. The card comes back tracked: the service
/// stamps the external issue ref's sync cursor on it and commits through <see cref="IUnitOfWork.SaveAsync"/>.
/// </summary>
public interface ITrackerCardStatePushStore
{
    /// <summary>
    /// The card with its external issue ref, column, board (with columns and workflow definitions) and revisions,
    /// tracked; null when no such card exists.
    /// </summary>
    Task<Card?> FindCardForPushAsync(Guid cardId, CancellationToken ct);
}
