using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IRunnerDefaultSettingsStore
{
    Task<RunnerRoutingSettings?> FindSnapshotAsync(CancellationToken ct);
    Task<RunnerRoutingSettings> LoadSettingsAsync(CancellationToken ct);
    Task<RunnerRoutingSettings> ReadSettingsAsync(CancellationToken ct);
    Task<List<RunnerRoutingRevision>> ListRevisionsAsync(long? beforeRevision, int take, CancellationToken ct);
    void AddSettings(RunnerRoutingSettings settings);
    void AddRevision(RunnerRoutingRevision revision);
    void RemoveKindDefaults(RunnerRoutingSettings settings);
    void AddKindDefault(RunnerKindDefault kindDefault);

    /// <summary>Returns false and discards tracked state after a failed initialization write.</summary>
    Task<bool> TrySaveInitializationAsync(CancellationToken ct);

    /// <summary>Returns the underlying exception on a concurrent revision conflict.</summary>
    Task<Exception?> SaveRevisionAsync(CancellationToken ct);
}
