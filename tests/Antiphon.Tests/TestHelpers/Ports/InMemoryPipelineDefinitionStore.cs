using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer store for service logic. Provider collation and constraints are covered on Postgres.</summary>
internal sealed class InMemoryPipelineDefinitionStore : IPipelineDefinitionStore
{
    private readonly InMemoryRows<PipelineDefinition> _definitions;
    private readonly InMemoryRows<PipelineDefinitionRevision> _revisions;
    private readonly InMemoryUnitOfWork _unitOfWork;
    private readonly Dictionary<Guid, PipelineDefinition> _tracked = [];
    private readonly List<PipelineDefinitionRevision> _pendingRevisions = [];

    public InMemoryPipelineDefinitionStore()
    {
        var database = new InMemoryDatabase();
        _definitions = database.Table(new InMemoryRows<PipelineDefinition>(row => row.Id), row => row.Id);
        _revisions = database.Table(new InMemoryRows<PipelineDefinitionRevision>(row => row.Id), row => row.Id);
        _unitOfWork = database.OpenUnitOfWork();
        _unitOfWork.Participate(Flush, Discard);
    }

    public PipelineDefinitionService CreateService() =>
        new(this, _unitOfWork, new InMemoryAdvisoryLocks(_unitOfWork), TimeProvider.System);

    public Task<IReadOnlyList<PipelineDefinition>> ListAsync(bool includeArchived, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PipelineDefinition>>(_definitions.Snapshot()
            .Where(row => includeArchived || row.ArchivedAt is null)
            .OrderBy(row => row.Name, StringComparer.Ordinal)
            .Select(LoadActiveRevision).ToArray());

    public Task<PipelineDefinition?> FindAsync(Guid id, CancellationToken ct)
    {
        if (_tracked.TryGetValue(id, out var tracked))
            return Task.FromResult<PipelineDefinition?>(tracked);
        var found = _definitions.FirstOrDefault(row => row.Id == id);
        if (found is not null)
            _tracked.Add(id, LoadActiveRevision(found));
        return Task.FromResult(found);
    }

    public Task<bool> NameExistsAsync(string name, CancellationToken ct) =>
        Task.FromResult(_definitions.Any(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase)));

    public Task<int> LatestRevisionNumberAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_revisions.Snapshot().Where(row => row.DefinitionId == id)
            .Select(row => row.RevisionNumber).DefaultIfEmpty().Max());

    public void AddDefinition(PipelineDefinition definition) => _tracked.Add(definition.Id, definition);

    public void AddRevision(PipelineDefinitionRevision revision) => _pendingRevisions.Add(revision);

    private PipelineDefinition LoadActiveRevision(PipelineDefinition definition)
    {
        definition.ActiveRevision = _revisions.FirstOrDefault(row => row.Id == definition.ActiveRevisionId);
        return definition;
    }

    private void Flush()
    {
        foreach (var revision in _pendingRevisions)
            _revisions.Insert(revision);
        _pendingRevisions.Clear();
        foreach (var definition in _tracked.Values)
        {
            if (!_definitions.Update(definition))
                _definitions.Insert(definition);
        }
    }

    private void Discard()
    {
        _tracked.Clear();
        _pendingRevisions.Clear();
    }
}
