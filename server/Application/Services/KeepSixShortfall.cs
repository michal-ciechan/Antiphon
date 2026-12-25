using System.Threading;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1320 S2. Shortfall for one standing orchestrator: the project's open count against
/// the stored target lowered by the absolute ceiling, or zero when that board has no
/// dispatchable card. A hold does not change the badge.
/// </summary>
public sealed class KeepSixShortfall(
    IKeepSixShortfallStore store,
    IAdvisoryLocks advisoryLocks,
    DispatchConcurrencySettingsService concurrency,
    TimeProvider clock)
{
    internal const string ReminderLock = "antiphon.keep-six.reminder";
    internal Task LockReminderAsync(CancellationToken ct) =>
        advisoryLocks.AcquireAsync(ReminderLock, ct);

    internal const int GraceMinutes = 3;
    internal const int BackoffMinutes = 15;

    internal static bool Accepts(Agent agent, AgentSession session) =>
        session.Status == SessionStatus.Running
        && session.SessionBackend == SessionBackend.PtyHost
        && session.CardId is null
        && agent.PolicyRefreshMode != PolicyRefreshMode.Off;

    internal static bool GraceElapsed(KeepSixOrchestrator row, KeepSixShortfall.Counts count, DateTime now)
    {
        var anchor = Latest(row.EnabledAt, count.LastDispatchAt, count.LastCompletionAt);
        return anchor is DateTime from && now >= from.AddMinutes(GraceMinutes);
    }

    internal static bool InBackoff(KeepSixOrchestrator row, DateTime now) =>
        row.LastReminderEnqueuedAt > now.AddMinutes(-BackoffMinutes)
        || row.LastAcknowledgedAt > now.AddMinutes(-BackoffMinutes);

    private static DateTime? Latest(DateTime? enabledAt, DateTimeOffset? lastCreate, DateTimeOffset? lastCompletion)
    {
        DateTime? latest = enabledAt;
        void Consider(DateTimeOffset? value)
        {
            if (value is not DateTimeOffset instant)
                return;
            var utc = instant.UtcDateTime;
            if (latest is null || utc > latest)
                latest = utc;
        }

        Consider(lastCreate);
        Consider(lastCompletion);
        return latest;
    }

    public const string BadgeOff = "off";
    public const string BadgeHealthy = "healthy";
    public const string BadgeUnderTarget = "under-target";
    public const int TopCardLimit = 5;

    /// <summary>
    /// CARD-1320 D1 witness. Production leaves this unset. A reminder test arms a counter on
    /// its own call so a shortfall read is visible without a process-wide tally.
    /// </summary>
    internal static readonly AsyncLocal<ReadProbeCounter?> ReadProbe = new();

    internal sealed class ReadProbeCounter
    {
        public int Count;
    }

    public sealed record Counts(
        int CountedOpen,
        int EffectiveTarget,
        int DispatchableBacklog,
        int Shortfall,
        IReadOnlyList<string> TopCards,
        DateTimeOffset? LastDispatchAt,
        DateTimeOffset? LastCompletionAt,
        string Badge);

    public async Task<IReadOnlyDictionary<Guid, Counts>> ReadAsync(
        IReadOnlyList<Agent> agents,
        IReadOnlyDictionary<Guid, KeepSixOrchestrator> rows,
        CancellationToken ct)
    {
        if (ReadProbe.Value is { } probe)
            probe.Count++;
        if (agents.Count == 0)
            return new Dictionary<Guid, Counts>();

        var boardIds = agents
            .Where(agent => agent.BoardId is Guid)
            .Select(agent => agent.BoardId!.Value)
            .Distinct()
            .ToArray();
        var boardProjects = await store.ReadBoardProjectsAsync(boardIds, ct).ConfigureAwait(false);
        var projectIds = boardProjects.Values.Distinct().ToArray();
        var asOf = clock.GetUtcNow().UtcDateTime;
        var candidatesByBoard = await store.ReadCandidatesAsync(boardIds, asOf, ct).ConfigureAwait(false);
        var byProject = await store.ReadProjectRollupsAsync(projectIds, ct).ConfigureAwait(false);

        var policies = projectIds.Length == 0
            ? null
            : await concurrency.ReadCoherentAsync(projectIds.Select(id => (Guid?)id).ToArray(), ct)
                .ConfigureAwait(false);

        var result = new Dictionary<Guid, Counts>(agents.Count);
        foreach (var agent in agents)
        {
            rows.TryGetValue(agent.Id, out var row);
            var enabled = row?.Enabled ?? false;
            var storedTarget = row?.Target ?? KeepSixOrchestrator.DefaultTarget;
            if (agent.BoardId is not Guid boardId
                || !boardProjects.TryGetValue(boardId, out var projectId))
            {
                result[agent.Id] = Absent(enabled, storedTarget);
                continue;
            }

            byProject.TryGetValue(projectId, out var rollup);
            var countedOpen = rollup?.Open ?? 0;
            var ceiling = policies?.For(projectId) is { } policy ? Ceiling(policy) : (int?)null;
            var effectiveTarget = ceiling is int cap ? Math.Min(storedTarget, cap) : storedTarget;
            candidatesByBoard.TryGetValue(boardId, out var candidates);
            var dispatchable = candidates ?? [];
            var shortfall = Compute(countedOpen, effectiveTarget, dispatchable.Count);
            result[agent.Id] = new Counts(
                countedOpen,
                effectiveTarget,
                dispatchable.Count,
                shortfall,
                dispatchable.Take(TopCardLimit).ToArray(),
                AsUtc(rollup?.LastCreated),
                AsUtc(rollup?.LastCompleted),
                Badge(enabled, shortfall));
        }

        return result;
    }

    /// <summary>
    /// LegacyOpen uses <see cref="EffectivePolicy.MaxParallel"/>. SeparateQueues adds
    /// <see cref="EffectivePolicy.MaxQueued"/> when that limit has a value.
    /// </summary>
    public static int Ceiling(EffectivePolicy policy) =>
        policy.Mode == DispatchConcurrencyMode.SeparateQueues && policy.MaxQueued is int queued
            ? policy.MaxParallel + queued
            : policy.MaxParallel;

    public static int Compute(int countedOpen, int effectiveTarget, int dispatchableBacklog) =>
        countedOpen >= effectiveTarget || dispatchableBacklog == 0
            ? 0
            : effectiveTarget - countedOpen;

    public static string Badge(bool enabled, int shortfall) =>
        !enabled ? BadgeOff : shortfall == 0 ? BadgeHealthy : BadgeUnderTarget;

    private static Counts Absent(bool enabled, int storedTarget) => new(
        0, storedTarget, 0, 0, [], null, null, Badge(enabled, 0));

    /// <summary>
    /// D-5's last create is the newest non-specialist <see cref="AgentTask.CreatedAt"/>.
    /// The GET field for that instant is <c>lastDispatchAt</c>.
    /// </summary>
    private static DateTimeOffset? AsUtc(DateTime? value) =>
        value is DateTime found
            ? new DateTimeOffset(DateTime.SpecifyKind(found, DateTimeKind.Utc))
            : null;
}
