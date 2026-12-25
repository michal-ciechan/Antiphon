using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the tracked reads and staged rows behind <c>MergeHelperOutcome</c>. The caller saves.
/// </summary>
public interface IMergeHelperOutcomeStore
{
    /// <summary>The owner task when it is Blocked with a current land request (tracked), or null.</summary>
    Task<AgentTask?> FindBlockedOwnerAsync(Guid ownerId, CancellationToken ct);

    /// <summary>The land request when it is pending and NeedsResolution (tracked), or null.</summary>
    Task<AgentTaskLandRequest?> FindUnresolvedRequestAsync(Guid requestId, CancellationToken ct);

    /// <summary>Stages a task event for the caller's next save.</summary>
    void AddEvent(AgentTaskEvent taskEvent);

    /// <summary>Stages a land notification for the caller's next save.</summary>
    void AddLandNotification(AgentTaskLandNotification note);
}
