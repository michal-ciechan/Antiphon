using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9: the untracked reads behind the prompt watchdog scan.</summary>
public interface IWatchdogStore
{
    /// <summary>Starting or Running sessions among <paramref name="liveSessionIds"/>.</summary>
    Task<List<WatchdogActiveSession>> ListActiveSessionsAsync(IReadOnlyList<Guid> liveSessionIds, CancellationToken ct);

    /// <summary>Up to two Dispatched or Working tasks bound to <paramref name="sessionId"/>.</summary>
    Task<List<Guid>> ListBoundWorkingTaskIdsAsync(Guid sessionId, CancellationToken ct);
}

/// <summary>One live session row the watchdog scan answers. The store query projects this.</summary>
public readonly record struct WatchdogActiveSession(Guid Id, AgentKind AgentKind, DateTime StartedAt);
