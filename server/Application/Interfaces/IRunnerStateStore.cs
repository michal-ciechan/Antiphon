using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-0727 D-6. The durable drain row. The directory hears about it only after the save. CARD-1729 Phase 9: the
/// database store is <c>DbRunnerStateStore</c> in Infrastructure/Data; a connection-less host uses the in-memory one, so
/// the save stays on the store rather than on a unit of work such a host does not have.
/// </summary>
public interface IRunnerStateStore
{
    /// <summary>The runner's row, tracked, or null when it has none yet.</summary>
    Task<SessionRunnerState?> FindAsync(string runnerId, CancellationToken ct);

    /// <summary>Adds the row when it is new, then saves.</summary>
    Task SaveAsync(SessionRunnerState row, CancellationToken ct);
}
