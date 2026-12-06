namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the untracked counts behind <c>SessionRunnerCatalogue</c>'s occupancy.</summary>
public interface ISessionRunnerCatalogueStore
{
    /// <summary>Non-specialist tasks Dispatched or Working on the desktop (no runner id) that hold a seat.</summary>
    Task<int> CountDesktopOccupiedAsync(CancellationToken ct);

    /// <summary>Sessions on <paramref name="runnerId"/> that are Created, Starting, Running or Stopping.</summary>
    Task<int> CountRunnerSessionsAsync(string runnerId, CancellationToken ct);

    /// <summary>Queued tasks for <paramref name="runnerId"/> with a remote worktree and no session yet.</summary>
    Task<int> CountRunnerPendingAsync(string runnerId, CancellationToken ct);
}
