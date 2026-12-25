using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IScheduleStore
{
    Task<List<Schedule>> ListDueAsync(DateTime now, CancellationToken ct);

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

    // ---- GitHub #185 ----

    /// <summary>Enabled event schedules waiting for any of <paramref name="kinds"/>.</summary>
    Task<List<Schedule>> ListEventSchedulesAsync(IReadOnlyCollection<ScheduleTriggerEvent> kinds, CancellationToken ct);

    /// <summary>Arms an enabled event schedule: NextFireAt = now and the event's fields; 0 when it is gone or disabled.</summary>
    Task<int> ArmAsync(Guid id, DateTime now, string eventJson, CancellationToken ct);

    /// <summary>Whether the session's transcript shows work (not queue or turn bookkeeping) after <paramref name="since"/>.</summary>
    Task<bool> HadActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct);

    /// <summary>When the schedule's latest fire before <paramref name="fireNumber"/> was claimed.</summary>
    Task<DateTime?> FindPreviousClaimedAtAsync(Guid id, int fireNumber, CancellationToken ct);

    /// <summary>The latest earlier fire that queued a message, with that message's id.</summary>
    Task<SchedulePreviousFire?> FindPreviousMessageAsync(Guid id, int fireNumber, CancellationToken ct);

    /// <summary>Whether a queued message is still waiting to be delivered.</summary>
    Task<bool> IsMessagePendingAsync(Guid messageId, CancellationToken ct);

    /// <summary>Enabled schedules whose creating task finished or key was revoked or expired, not yet handled.</summary>
    Task<List<ScheduleCreatorEnd>> ListEndedCreatorsAsync(DateTime now, CancellationToken ct);

    /// <summary>The agent a session belongs to (its persistent session, or the session's standing agent).</summary>
    Task<Agent?> FindAgentBySessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The agents running the open tasks delegated by <paramref name="taskId"/> or reporting to <paramref name="sessionId"/>.</summary>
    Task<HashSet<Guid>> ListDelegateAgentIdsAsync(Guid? taskId, Guid? sessionId, CancellationToken ct);

    // ---- GitHub #257 ----

    /// <summary>The schedule's latest fire before <paramref name="fireNumber"/>, untracked.</summary>
    Task<ScheduleFire?> FindPreviousFireAsync(Guid id, int fireNumber, CancellationToken ct);

    /// <summary>Command fires that ended changed or failed since <paramref name="since"/> and that nobody has marked seen, newest first.</summary>
    Task<List<ScheduleCommandNotice>> ListCommandNoticesAsync(DateTime since, CancellationToken ct);

    /// <summary>Every command fire still marked running becomes failed with <paramref name="detail"/> (and its schedule's last outcome).</summary>
    Task<int> FailRunningCommandsAsync(DateTime now, string detail, CancellationToken ct);
}

/// <summary>GitHub #257: a changed or failed command fire nobody has marked seen, for Needs me.</summary>
public sealed record ScheduleCommandNotice(
    Guid ScheduleId,
    string ScheduleName,
    string? CreatorLogin,
    string? CommandRequestJson,
    int FireNumber,
    ScheduleFireOutcome Outcome,
    string? Detail,
    string? CommandRunJson,
    DateTime CompletedAt);

/// <summary>
/// GitHub #185: a schedule whose creator ended. <paramref name="SuccessorTaskId"/> / <paramref name="SuccessorSessionId"/> are
/// a finished task's parent task and the session it reports to; <paramref name="KeyOwnerLogin"/> a revoked key's owner.
/// </summary>
public sealed record ScheduleCreatorEnd(
    Guid ScheduleId,
    ScheduleCreatorKind Kind,
    ScheduleCreatorEndPolicy Policy,
    string Reason,
    Guid? SuccessorTaskId,
    Guid? SuccessorSessionId,
    string? KeyOwnerLogin);

public sealed record SchedulePreviousFire(int FireNumber, Guid? TargetId);

public sealed record ScheduleTargets(Guid Id, Guid? AgentId, Guid? CardId);
