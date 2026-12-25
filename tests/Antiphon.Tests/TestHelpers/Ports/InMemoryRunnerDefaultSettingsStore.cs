using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer runner defaults store for service decision tests.</summary>
internal sealed class InMemoryRunnerDefaultSettingsStore : IRunnerDefaultSettingsStore
{
    private readonly InMemoryUnitOfWork _unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
    private readonly List<RunnerRoutingRevision> _revisions = [];
    private RunnerRoutingSettings? _saved;
    private RunnerRoutingSettings? _tracked;
    private RunnerRoutingRevision? _pendingRevision;

    public InMemoryRunnerDefaultSettingsStore() => _unitOfWork.Participate(Flush, Discard);

    public Task<RunnerRoutingSettings?> FindSnapshotAsync(CancellationToken ct) =>
        Task.FromResult(_saved is null ? null : Copy(_saved));

    public Task<RunnerRoutingSettings> LoadSettingsAsync(CancellationToken ct) =>
        Task.FromResult(_tracked ??= Copy(_saved!));

    public Task<RunnerRoutingSettings> ReadSettingsAsync(CancellationToken ct) =>
        Task.FromResult(Copy(_saved!));

    public Task<List<RunnerRoutingRevision>> ListRevisionsAsync(long? beforeRevision, int take, CancellationToken ct) =>
        Task.FromResult(_revisions.Where(r => beforeRevision is null || r.Revision < beforeRevision)
            .OrderByDescending(r => r.Revision).Take(take).Select(InMemoryRows<RunnerRoutingRevision>.Copy).ToList());

    public void AddSettings(RunnerRoutingSettings settings) => _tracked = settings;

    public void AddRevision(RunnerRoutingRevision revision) => _pendingRevision = revision;

    public void RemoveKindDefaults(RunnerRoutingSettings settings) => settings.KindDefaults.Clear();

    public void AddKindDefault(RunnerKindDefault kindDefault) => _tracked!.KindDefaults.Add(kindDefault);

    public async Task<bool> TrySaveInitializationAsync(CancellationToken ct)
    {
        await _unitOfWork.SaveAsync(ct);
        return true;
    }

    public async Task<Exception?> SaveRevisionAsync(CancellationToken ct)
    {
        await _unitOfWork.SaveAsync(ct);
        return null;
    }

    private void Flush()
    {
        _saved = Copy(_tracked!);
        _revisions.Add(InMemoryRows<RunnerRoutingRevision>.Copy(_pendingRevision!));
        Discard();
    }

    private void Discard()
    {
        _tracked = null;
        _pendingRevision = null;
    }

    private static RunnerRoutingSettings Copy(RunnerRoutingSettings row)
    {
        var copy = InMemoryRows<RunnerRoutingSettings>.Copy(row);
        copy.KindDefaults = row.KindDefaults.Select(InMemoryRows<RunnerKindDefault>.Copy).ToList();
        return copy;
    }
}
