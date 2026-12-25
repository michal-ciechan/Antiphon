namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>DeliverableBundleService</c> reads at settlement, on the settling caller's context.
/// <see cref="Workspaces"/>, <see cref="Work"/> and <see cref="RowLocks"/> are the workspace-context store, unit of work
/// and row locks over that same context, from which the service builds the ref-only workspace resolver as it did before.
/// </summary>
public interface IDeliverableBundleStore
{
    /// <summary>The card's identifier, untracked, or null (first row).</summary>
    Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct);

    ITaskWorkspaceContextStore Workspaces { get; }

    IUnitOfWork Work { get; }

    IRowLocks RowLocks { get; }
}
