namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the persistence behind <c>TerminalTaskResidue</c>.</summary>
public interface ITerminalTaskResidueStore
{
    /// <summary>
    /// The ids of the parent session's queued notes under <paramref name="conversationKey"/> that this task wrote and
    /// that are still Pending with no delivery attempt, untracked.
    /// </summary>
    Task<List<Guid>> ListUntypedWaitNotesAsync(
        Guid parentSessionId, string conversationKey, Guid taskId, CancellationToken ct);
}
