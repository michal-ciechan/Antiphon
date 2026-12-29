using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>One open (non-terminal) task bound to a census session.</summary>
public sealed record RunnerResetTaskRow(Guid TaskId, AgentTaskStatus Status, bool LandInFlight);

/// <summary>A non-terminal server session that the census joins, with its open tasks and its AlwaysOn owner.</summary>
public sealed record RunnerResetSessionRow(
    Guid SessionId, SessionStatus Status, DateTime StartedAt, IReadOnlyList<RunnerResetTaskRow> Tasks, bool AlwaysOn)
{
    public IReadOnlyDictionary<Guid, int> Attempts { get; init; } = new Dictionary<Guid, int>();
}

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>RunnerRetireService</c>. Drain rows and the sessions a forced
/// retirement fails are read tracked, so the service's <see cref="IUnitOfWork.SaveAsync"/> on the same scope writes them.
/// </summary>
public interface IRunnerRetireStore
{
    /// <summary>Draining rows marked retire-when-idle and not yet retired, tracked.</summary>
    Task<List<SessionRunnerState>> ListRetiringAsync(CancellationToken ct);

    /// <summary>Whether any session bound to the runner is neither Stopped nor Failed.</summary>
    Task<bool> HasBoundSessionAsync(string runnerId, CancellationToken ct);

    /// <summary>The runner's Queued tasks with no session yet, untracked.</summary>
    Task<List<Guid>> ListQueuedUnboundTaskIdsAsync(string runnerId, CancellationToken ct);

    /// <summary>The runner's drain row, tracked (SingleOrDefault).</summary>
    Task<SessionRunnerState?> FindStateAsync(string runnerId, CancellationToken ct);

    /// <summary>The runner's sessions that are neither Stopped nor Failed, tracked.</summary>
    Task<List<AgentSession>> ListBoundSessionsAsync(string runnerId, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    /// <summary>
    /// CARD-2436 D-2: the reset census join, untracked. Every session that is neither Stopped nor Failed and is bound to
    /// the runner or listed by it (<paramref name="listedIds"/>), with its open tasks (Queued, Dispatched, Working,
    /// Blocked) and whether an AlwaysOn agent owns it (<c>PersistentSessionId</c> or <c>StandingAgentId</c>).
    /// </summary>
    Task<List<RunnerResetSessionRow>> ListResetSessionsAsync(string runnerId, IReadOnlyCollection<Guid> listedIds, CancellationToken ct);

    /// <summary>Lock the admitted task and session rows in ID order and refresh the drain under lock.</summary>
    Task<(List<AgentTask> Tasks, List<AgentSession> Sessions)> LockResetRowsAsync(
        SessionRunnerState state, Guid[] taskIds, Guid[] sessionIds, CancellationToken ct);
}
