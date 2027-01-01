using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IDispatchConcurrencySettingsStore
{
    Task<DispatchConcurrencySettings?> FindScopeAsync(string scope, bool tracking, CancellationToken ct);
    Task<List<DispatchConcurrencySettings>> ReadScopesAsync(string[] scopes, CancellationToken ct);
    Task<Guid?> FindSettingsIdAsync(string scope, CancellationToken ct);
    Task<List<DispatchConcurrencyRevision>> ListRevisionsAsync(Guid settingsId, long? beforeRevision, int take, CancellationToken ct);
    /// <summary>The project's queued, dispatched and working tasks, without specialists. Null is its own bucket.</summary>
    Task<List<TaskPopulationRow>> ReadOpenAsync(Guid? projectId, CancellationToken ct);
    Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct);
    Task<(long Global, long Project)> CurrentRevisionsAsync(Guid? projectId, CancellationToken ct);
    void AddSettings(DispatchConcurrencySettings row);
    void AddRevision(DispatchConcurrencyRevision row);
    void DetachSettingsAndRevisions();
    bool IsInitializationWriteFailure(Exception exception);
    bool IsRevisionWriteConflict(Exception exception);
}
