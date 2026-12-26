using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>In-memory <see cref="IHostLoadIngestStore"/> over the committed rows of an <see cref="InMemoryUnitOfWork"/>.</summary>
internal sealed class InMemoryHostLoadIngestStore : IHostLoadIngestStore
{
    private readonly InMemoryRows<HostLoadSampleIdentity> _identities;
    private readonly List<Action> _writes = [];

    public InMemoryRows<HostLoadIngestCursor> Cursors { get; }
    public InMemoryRows<HostLoadSampleRecord> Samples { get; }

    public InMemoryHostLoadIngestStore(InMemoryUnitOfWork unit)
    {
        Cursors = unit.Database.Table(new InMemoryRows<HostLoadIngestCursor>(c => c.RunnerId), c => c.RunnerId);
        Samples = unit.Database.Table(new InMemoryRows<HostLoadSampleRecord>(
            s => (s.RunnerStoreId, s.BootId, s.Sequence)), s => (s.RunnerStoreId, s.BootId, s.Sequence));
        _identities = unit.Database.Table(new InMemoryRows<HostLoadSampleIdentity>(
            i => (i.RunnerStoreId, i.BootId, i.Sequence)), i => (i.RunnerStoreId, i.BootId, i.Sequence));
        unit.Participate(() =>
        {
            foreach (var write in _writes)
                write();
            _writes.Clear();
        }, _writes.Clear);
    }

    public Task<HostLoadIngestCursor?> FindCursorAsync(string runnerId, CancellationToken ct)
    {
        var cursor = Cursors.FirstOrDefault(c => c.RunnerId == runnerId);
        if (cursor is not null)
            _writes.Add(() => Cursors.Update(cursor));
        return Task.FromResult(cursor);
    }

    public Task<List<HostLoadSampleIdentity>> FindIdentitiesAsync(
        IEnumerable<(Guid Store, Guid Boot, long Seq)> keys, CancellationToken ct)
    {
        var requested = keys.ToHashSet();
        return Task.FromResult(_identities.Snapshot()
            .Where(i => requested.Contains((i.RunnerStoreId, i.BootId, i.Sequence))).ToList());
    }

    public void AddIdentity(HostLoadSampleIdentity identity) => _writes.Add(() => _identities.Insert(identity));
    public void AddSample(HostLoadSampleRecord sample) => _writes.Add(() => Samples.Insert(sample));
    public void AddCursor(HostLoadIngestCursor cursor) => _writes.Add(() => Cursors.Insert(cursor));
}
