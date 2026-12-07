using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the open-task read behind <c>HostStatsAntiphonCounters</c>, on the read's own scope.
/// </summary>
public interface IHostStatsCountersStore
{
    /// <summary>One untracked row per Queued, Dispatched, Working or Blocked task. Never cards or session history.</summary>
    Task<List<HostStatsTaskRow>> ListOpenTaskRowsAsync(CancellationToken ct);
}

/// <summary>An open task as the host stats counters group it (moved from <c>HostStatsAntiphonCounters</c>, unchanged).</summary>
public sealed record HostStatsTaskRow(
    AgentTaskRole Role,
    AgentKind AgentKind,
    string? RunnerId,
    AgentTaskStatus Status,
    bool CapacityWaitRetained,
    bool HasLand,
    Guid? AgentSessionId = null,
    bool PendingMirror = false);
