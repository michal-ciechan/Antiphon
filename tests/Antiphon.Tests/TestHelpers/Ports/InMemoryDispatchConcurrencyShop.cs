using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer settings tests with separate read snapshots and tracked writes.</summary>
internal sealed class InMemoryDispatchConcurrencyShop
{
    private readonly InMemoryDatabase _database = new();
    private readonly InMemoryRows<DispatchConcurrencySettings> _settings;
    private readonly InMemoryRows<DispatchConcurrencyRevision> _revisions;
    private readonly DelegationSettings _seed;

    public InMemoryDispatchConcurrencyShop(DelegationSettings? seed = null)
    {
        _seed = seed ?? DispatchConcurrencyTestHost.BoundSettings();
        _settings = _database.Table(new InMemoryRows<DispatchConcurrencySettings>(row => row.Id), row => row.Id);
        _revisions = _database.Table(new InMemoryRows<DispatchConcurrencyRevision>(row => row.Id), row => row.Id);
    }

    public Guid ProjectP { get; } = Guid.NewGuid();
    public Guid ProjectQ { get; } = Guid.NewGuid();
    public MockEventBus Bus { get; } = new();
    public int HistoryCount => _revisions.Snapshot().Count;

    public DispatchConcurrencySettingsService Service(DelegationSettings? seed = null)
    {
        var unitOfWork = _database.OpenUnitOfWork();
        return new(new Store(this, unitOfWork), unitOfWork, new InMemoryAdvisoryLocks(unitOfWork),
            Options.Create(seed ?? _seed), new FakeTimeProvider(DispatchConcurrencyTestHost.SeedInstant), Bus);
    }

    public Task<DispatchConcurrencyGlobalDto> ReadGlobalAsync() => Service().GetGlobalAsync(default);
    public Task<DispatchConcurrencyProjectDto> ReadProjectAsync(Guid id) => Service().GetProjectAsync(id, default);

    public Task<DispatchConcurrencyGlobalDto> PutGlobalAsync(long revision, string overrides, string reason, string provenance = "Human") =>
        Service().PutGlobalAsync(DispatchConcurrencyTestHost.Put(revision, overrides, reason, provenance), null, default);

    public Task<DispatchConcurrencyProjectDto> PutProjectAsync(Guid id, long revision, long globalRevision,
        string overrides, string reason, string provenance = "Human") =>
        Service().PutProjectAsync(id, DispatchConcurrencyTestHost.Put(revision, overrides, reason, provenance, globalRevision), null, default);

    private sealed class Store : IDispatchConcurrencySettingsStore
    {
        private readonly InMemoryDispatchConcurrencyShop _shop;
        private readonly Dictionary<string, DispatchConcurrencySettings> _tracked = new(StringComparer.Ordinal);
        private readonly List<DispatchConcurrencyRevision> _pending = [];

        public Store(InMemoryDispatchConcurrencyShop shop, InMemoryUnitOfWork unitOfWork)
        {
            _shop = shop;
            unitOfWork.Participate(Flush, DetachSettingsAndRevisions);
        }

        public Task<DispatchConcurrencySettings?> FindScopeAsync(string scope, bool tracking, CancellationToken ct)
        {
            if (tracking && _tracked.TryGetValue(scope, out var tracked))
                return Task.FromResult<DispatchConcurrencySettings?>(tracked);
            var row = _shop._settings.FirstOrDefault(row => row.ScopeKey == scope);
            if (tracking && row is not null)
                _tracked.Add(scope, row);
            return Task.FromResult(row);
        }

        public Task<List<DispatchConcurrencySettings>> ReadScopesAsync(string[] scopes, CancellationToken ct) =>
            Task.FromResult(_shop._settings.Snapshot().Where(row => scopes.Contains(row.ScopeKey)).ToList());

        public async Task<Guid?> FindSettingsIdAsync(string scope, CancellationToken ct) =>
            (await FindScopeAsync(scope, tracking: false, ct))?.Id;

        public Task<List<DispatchConcurrencyRevision>> ListRevisionsAsync(Guid settingsId, long? beforeRevision, int take, CancellationToken ct) =>
            Task.FromResult(_shop._revisions.Snapshot().Where(row => row.SettingsId == settingsId
                && (beforeRevision is null || row.Revision < beforeRevision))
                .OrderByDescending(row => row.Revision).Take(take).ToList());

        public Task<List<TaskPopulationRow>> ReadPopulationAsync(Guid? projectId, CancellationToken ct) => Task.FromResult(new List<TaskPopulationRow>());

        public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) =>
            Task.FromResult(projectId == _shop.ProjectP || projectId == _shop.ProjectQ);

        public async Task<(long Global, long Project)> CurrentRevisionsAsync(Guid? projectId, CancellationToken ct) =>
            ((await FindScopeAsync(DispatchConcurrencySettings.GlobalScopeKey, tracking: false, ct))!.Revision,
                projectId is Guid id ? (await FindScopeAsync(id.ToString("D"), tracking: false, ct))?.Revision ?? 0 : 0);

        public void AddSettings(DispatchConcurrencySettings row) => _tracked.Add(row.ScopeKey, row);
        public void AddRevision(DispatchConcurrencyRevision row) => _pending.Add(row);

        public void DetachSettingsAndRevisions()
        {
            _tracked.Clear();
            _pending.Clear();
        }

        public bool IsInitializationWriteFailure(Exception exception) => false;
        public bool IsRevisionWriteConflict(Exception exception) => false;

        private void Flush()
        {
            foreach (var row in _tracked.Values)
                if (!_shop._settings.Update(row))
                    _shop._settings.Insert(row);
            foreach (var revision in _pending)
                _shop._revisions.Insert(revision);
            _pending.Clear();
        }
    }
}
