using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A Starting session and the runner it launched on (null for the desktop).</summary>
public sealed record StartingSession(Guid Id, string? RunnerId);

/// <summary>A Dispatched task and the Starting session it launched into.</summary>
public sealed record DispatchedLaunch(Guid TaskId, Guid SessionId);

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads and the staged events behind <c>OperatorShutdownCoordinator</c>.
/// Events are saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IOperatorShutdownStore
{
    /// <summary>The ids of every Starting session.</summary>
    Task<List<Guid>> ListStartingSessionIdsAsync(CancellationToken ct);

    /// <summary>How many distinct sessions of <paramref name="sessionIds"/> have a Dispatched task.</summary>
    Task<int> CountDispatchedSessionsAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>Every Starting session with its runner id.</summary>
    Task<List<StartingSession>> ListStartingSessionsAsync(CancellationToken ct);

    /// <summary>The Dispatched tasks whose session is one of <paramref name="sessionIds"/>.</summary>
    Task<List<DispatchedLaunch>> ListDispatchedLaunchesAsync(Guid[] sessionIds, CancellationToken ct);

    /// <summary>Stages a task event for the next save.</summary>
    void AddEvent(AgentTaskEvent taskEvent);
}
