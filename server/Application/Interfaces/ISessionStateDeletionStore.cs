namespace Antiphon.Server.Application.Interfaces;

public interface ISessionStateDeletionStore
{
    Task<Guid[]> SessionIdsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct);

    /// <summary>Fence new cards and sessions until transaction end. Retry in a fresh transaction
    /// if a card arrived while acquiring the locks.</summary>
    Task<bool> TryLockMembershipAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct);
}
