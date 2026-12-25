using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer chain tests. Save races and provider tracking behavior are covered on PostgreSQL.</summary>
internal sealed class InMemoryComplexityChainStore : IComplexityChainStore
{
    private readonly InMemoryUnitOfWork _work;
    private readonly Dictionary<Guid, ComplexityChain> _pending = [];

    public InMemoryComplexityChainStore(InMemoryUnitOfWork work)
    {
        _work = work;
        Chains = work.Database.Table(new InMemoryRows<ComplexityChain>(c => c.Id), c => c.Id);
        work.Participate(() =>
        {
            foreach (var chain in _pending.Values)
                if (!Chains.Update(chain))
                    Chains.Insert(chain);
            _pending.Clear();
        }, _pending.Clear);
    }

    public InMemoryRows<ComplexityChain> Chains { get; }

    public async Task<ComplexityChain?> FindActiveAsync(
        AgentTaskRole? role, TaskComplexity complexity, TimeProvider time, CancellationToken ct) =>
        (await LoadAsync(c => c.Role == role && c.Complexity == complexity, time, ct)).FirstOrDefault();

    public Task<IReadOnlyList<ComplexityChain>> ListActiveRoleCellsAsync(TimeProvider time, CancellationToken ct) =>
        LoadAsync(c => c.Role is not null, time, ct);

    public Task<ComplexityChainAgentLabel?> FindAgentLabelAsync(Guid id, CancellationToken ct) =>
        throw new NotSupportedException();

    public void Add(ComplexityChain chain) => _pending.Add(chain.Id, chain);

    public async Task<ChainWriteConflict?> TrySaveChainAsync(CancellationToken ct)
    {
        await _work.SaveAsync(ct);
        return null;
    }

    private async Task<IReadOnlyList<ComplexityChain>> LoadAsync(
        Func<ComplexityChain, bool> match, TimeProvider time, CancellationToken ct)
    {
        var rows = Chains.Snapshot()
            .Where(c => c.ClearedAt is null && match(c))
            .Select(c => _pending.GetValueOrDefault(c.Id, c))
            .ToList();
        var now = time.GetUtcNow().UtcDateTime;
        var expired = rows.Where(c => c.ClearIfExpired(now)).ToList();
        if (expired.Count > 0)
        {
            foreach (var row in expired)
                _pending[row.Id] = row;
            await _work.SaveAsync(ct);
        }

        var live = rows.Where(c => c.ClearedAt is null).ToList();
        foreach (var row in live)
            _pending[row.Id] = row;
        return live;
    }
}
