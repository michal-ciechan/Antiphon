using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>SubscriptionUsageMonitorService</c>'s live-session sweep.
/// The singleton resolves it from each per-step scope; reads are untracked and <see cref="AddSample"/> is committed by
/// that scope's <see cref="IUnitOfWork.SaveAsync"/>.
/// </summary>
public interface ISubscriptionUsageMonitorStore
{
    /// <summary>Running sessions whose kind is one of <paramref name="eligibleKinds"/>.</summary>
    Task<List<(Guid Id, AgentKind Kind)>> ListEligibleSessionsAsync(AgentKind[] eligibleKinds, CancellationToken ct);

    /// <summary>The agents whose persistent-session pointer is one of <paramref name="sessionIdTexts"/>.</summary>
    Task<List<Agent>> ListClaimingAgentsAsync(IReadOnlyCollection<string> sessionIdTexts, CancellationToken ct);

    /// <summary>The newest stored sample time per session, for the sessions that have one.</summary>
    Task<Dictionary<Guid, DateTime>> NewestSampleAtAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's shared Working read, tagged
    /// <c>session-state.fallback.subscriptionusagemon.pollsessionasync</c> as the static read from
    /// <c>SubscriptionUsageMonitorService.PollSessionAsync</c> was.
    /// </summary>
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasPendingMessagesAsync(Guid sessionId, CancellationToken ct);

    void AddSample(SubscriptionUsageSample sample);
}
