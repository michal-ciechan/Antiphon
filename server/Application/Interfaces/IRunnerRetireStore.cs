using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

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
}
