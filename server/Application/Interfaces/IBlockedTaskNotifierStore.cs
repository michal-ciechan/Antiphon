using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and the add behind <c>BlockedTaskNotifier</c> and
/// <c>BlockedSeatEscalationNotifier</c> (the same three reads), on the scoped context; the
/// caller's unit of work saves each event added (HumanNotified, BlockedSeatEscalated).
/// </summary>
public interface IBlockedTaskNotifierStore
{
    /// <summary>The ids of the digest-enabled chat channels (untracked).</summary>
    Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct);

    /// <summary>The Blocked tasks that are not specialist work (untracked).</summary>
    Task<List<AgentTask>> ListBlockedTasksAsync(CancellationToken ct);

    /// <summary>Every event of the given tasks (untracked).</summary>
    Task<List<AgentTaskEvent>> ListEventsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct);

    void AddEvent(AgentTaskEvent taskEvent);
}
