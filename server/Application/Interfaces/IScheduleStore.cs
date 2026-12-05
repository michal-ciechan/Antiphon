using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IScheduleStore
{
    Task<List<Schedule>> ListDueAsync(DateTime now, CancellationToken ct);

    Task<List<ScheduleFire>> ListDiskRetriesAsync(DateTime deferredBefore, DateTime staleBefore, CancellationToken ct);

    Task<bool> TryClaimDiskRetryAsync(ScheduleFire observed, DateTime leaseAt, CancellationToken ct);

    Task<bool> LockDiskRetryAsync(Guid scheduleId, int number, DateTime leaseAt, CancellationToken ct);

    Task<Schedule?> FindDetachedAsync(Guid id, CancellationToken ct);

    Task<int> ClaimAsync(Guid id, int seenCount, DateTime? seenNext, int fireNumber, DateTime? next, DateTime now, bool manual, CancellationToken ct);

    void Add(Schedule row);

    void Add(ScheduleFire row);

    Task<Schedule?> FindTrackedAsync(Guid id, CancellationToken ct);

    Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct);

    Task<SessionQueuedMessage?> FindMessageAsync(Guid qid, CancellationToken ct);

    Task<Card?> FindFireCardAsync(Guid cardId, CancellationToken ct);

    Task<Card?> FindCardActionTargetAsync(Guid cardId, CancellationToken ct);

    Task<Card?> FindPreviewCardAsync(Guid cardId, CancellationToken ct);

    Task<SchedulePreviousFire?> FindPreviousTaskAsync(Guid id, int fireNumber, CancellationToken ct);

    Task<SchedulePreviousFire?> FindPreviousReviewRunAsync(Guid id, int fireNumber, CancellationToken ct);

    Task<ScheduleFire?> FindFireAsync(Guid scheduleId, int fireNumber, CancellationToken ct);

    Task<List<Guid>> ListIdsAsync(CancellationToken ct);

    Task<List<Guid>> FindExtraFireIdsAsync(Guid id, int keep, CancellationToken ct);

    Task<int> DeleteFiresAsync(List<Guid> extra, CancellationToken ct);

    Task<List<Schedule>> ListAsync(Guid? agentId, Guid? cardId, Guid? boardId, bool? enabled, CancellationToken ct);

    Task<Schedule?> FindWithTargetsAsync(Guid id, CancellationToken ct);

    Task<List<ScheduleFire>> ListRecentFiresAsync(Guid id, CancellationToken ct);

    Task<ScheduleTargets?> FindTargetsAsync(Guid id, CancellationToken ct);

    Task<int> DeleteAsync(Guid id, CancellationToken ct);

    Task ReloadAsync(Schedule row, CancellationToken ct);

    Task<AgentKind?> FindAgentKindAsync(Guid agentId, CancellationToken ct);

    Task<bool> IsKeepSixAsync(Guid id, CancellationToken ct);

    Task<int> CountActiveBoardSessionsAsync(Guid boardId, SessionStatus[] activeStatuses, CancellationToken ct);

    Task<ModelAvailabilityHold?> FindActiveHoldAsync(AgentKind k, DateTime now, CancellationToken ct);

    Task<bool> IsSessionWorkingAsync(Guid id, CancellationToken ct);

    Task<Agent> ResolveStandingAgentAsync(string reference, string field, CancellationToken ct);
}

public sealed record SchedulePreviousFire(int FireNumber, Guid? TargetId);

public sealed record ScheduleTargets(Guid Id, Guid? AgentId, Guid? CardId);
