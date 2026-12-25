using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the host budget rows and their audit incidents (<c>HostBudgetService</c>). Writes join
/// the shared <see cref="IUnitOfWork"/>: <see cref="Add"/> and <see cref="AddAudit"/> stage, and a found row is the
/// unit of work's own instance, committed by its save.
/// </summary>
public interface IHostBudgetStore
{
    /// <summary>Every budget row, untracked, by host id.</summary>
    Task<IReadOnlyDictionary<string, HostBudget>> ListAsync(CancellationToken ct);

    /// <summary>The host's budget row, untracked, or null.</summary>
    Task<HostBudget?> FindAsync(string hostId, CancellationToken ct);

    /// <summary>The host's budget row, tracked by the unit of work, or null.</summary>
    Task<HostBudget?> FindTrackedAsync(string hostId, CancellationToken ct);

    void Add(HostBudget budget);

    void AddAudit(AgentIncident incident);
}
