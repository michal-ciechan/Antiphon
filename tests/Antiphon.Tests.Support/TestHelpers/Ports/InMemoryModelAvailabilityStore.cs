using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IModelAvailabilityStore"/>, one unit of work over a shared
/// <see cref="Rows"/> table (open a store per unit of work, as a test opens a context). Like the EF store's context it
/// resolves identity (a hold read twice is the same instance), hides a staged hold from reads until
/// <see cref="SaveAsync"/>, and on save writes back every hold it returned and inserts the staged ones. Disposing is a
/// no-op so a test can hold it as it held a context.
/// </summary>
internal sealed class InMemoryModelAvailabilityStore(InMemoryRows<ModelAvailabilityHold> rows)
    : IModelAvailabilityStore, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ModelAvailabilityHold> _tracked = [];
    private readonly List<ModelAvailabilityHold> _staged = [];

    public InMemoryModelAvailabilityStore() : this(new InMemoryRows<ModelAvailabilityHold>(hold => hold.Id))
    {
    }

    public InMemoryRows<ModelAvailabilityHold> Rows { get; } = rows;

    public Task<IReadOnlyList<ModelAvailabilityHold>> ListLiveAsync(DateTime now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelAvailabilityHold>>(Track(h => IsLive(h, now))
            .OrderBy(h => h.Kind).ThenBy(h => h.ModelAlias, StringComparer.Ordinal).ToList());

    public Task<IReadOnlyList<(AgentKind Kind, string ModelAlias)>> LiveKeysAsync(DateTime now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(AgentKind Kind, string ModelAlias)>>(Rows.Snapshot()
            .Where(h => IsLive(h, now)).Select(h => (h.Kind, h.ModelAlias)).ToList());

    public Task<IReadOnlyList<ModelAvailabilityHold>> ListSweepableAsync(DateTime now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ModelAvailabilityHold>>(Track(h => h.ClearedAt == null && (
            (h.DisabledUntil != null && h.DisabledUntil <= now)
            || (h.DisabledUntil == null && h.Source == ModelAvailabilitySource.AutoDetected))).ToList());

    public Task<ModelAvailabilityHold?> FindOpenAsync(AgentKind kind, string alias, CancellationToken ct) =>
        Task.FromResult(Track(h => h.Kind == kind
            && string.Equals(h.ModelAlias, alias, StringComparison.Ordinal) && h.ClearedAt == null).FirstOrDefault());

    /// <summary>The (kind, alias) of every <see cref="ListOpenForAliasAsync"/> call.</summary>
    public List<(AgentKind Kind, string Alias)> AliasReads { get; } = [];

    public Task<IReadOnlyList<ModelAvailabilityHold>> ListOpenForAliasAsync(
        AgentKind kind, string alias, string kindWideAlias, CancellationToken ct)
    {
        lock (_gate)
            AliasReads.Add((kind, alias));
        return Task.FromResult<IReadOnlyList<ModelAvailabilityHold>>(Track(h => h.Kind == kind && h.ClearedAt == null
            && (string.Equals(h.ModelAlias, alias, StringComparison.Ordinal)
                || string.Equals(h.ModelAlias, kindWideAlias, StringComparison.Ordinal))).ToList());
    }

    public void Add(ModelAvailabilityHold hold)
    {
        lock (_gate)
        {
            if (hold.Id == Guid.Empty)
                hold.Id = Guid.NewGuid();
            _staged.Add(hold);
        }
    }

    public Task SaveAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var hold in _tracked.Values)
                Rows.Update(hold);
            foreach (var hold in _staged)
            {
                // (Kind, ModelAlias) is unique among open holds.
                if (!Rows.TryInsert(hold, existing => existing.ClearedAt == null && hold.ClearedAt == null
                        && existing.Kind == hold.Kind && existing.ModelAlias == hold.ModelAlias))
                    throw new InvalidOperationException($"An open hold for {hold.Kind}/{hold.ModelAlias} already exists.");
                _tracked[hold.Id] = hold;
            }
            _staged.Clear();
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static bool IsLive(ModelAvailabilityHold hold, DateTime now) =>
        hold.ClearedAt == null && (hold.DisabledUntil == null || hold.DisabledUntil > now);

    /// <summary>The stored rows matching <paramref name="match"/>, as this unit of work's tracked instances.</summary>
    private List<ModelAvailabilityHold> Track(Func<ModelAvailabilityHold, bool> match)
    {
        lock (_gate)
        {
            var result = new List<ModelAvailabilityHold>();
            foreach (var row in Rows.Snapshot().Where(match))
            {
                if (!_tracked.TryGetValue(row.Id, out var tracked))
                    _tracked[row.Id] = tracked = row;
                result.Add(tracked);
            }
            return result;
        }
    }
}
