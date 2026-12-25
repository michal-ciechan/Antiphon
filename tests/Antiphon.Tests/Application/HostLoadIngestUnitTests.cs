using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class HostLoadIngestUnitTests
{
    [Test]
    public async Task Direct_key_change_starts_a_new_cursor()
    {
        var database = new InMemoryDatabase();
        var unit = database.OpenUnitOfWork();
        var store = new IngestStore(unit);
        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();
        store.Cursors.Insert(new HostLoadIngestCursor { RunnerId = "desktop", RunnerStoreId = storeA });
        var settings = new HostLoadHistorySettings { DirectRunnerKey = "server2-direct" };
        var service = new HostLoadIngestService(store, unit, new InMemoryAdvisoryLocks(unit),
            Options.Create(settings), new HostLoadCounterCache(), TimeProvider.System);

        var receipt = await service.IngestAsync(Batch(storeB), CancellationToken.None);

        receipt.Inserted.ShouldBe(1);
        store.Cursors.Snapshot().Single(c => c.RunnerId == "server2-direct").RunnerStoreId.ShouldBe(storeB);
        store.Cursors.Snapshot().Single(c => c.RunnerId == "desktop").RunnerStoreId.ShouldBe(storeA);
        store.Samples.Snapshot().Single().RunnerId.ShouldBe("server2-direct");
    }

    private static HostLoadIngestBatch Batch(Guid store)
    {
        var boot = Guid.NewGuid();
        var source = new HostLoadSource("local", store, boot, 1);
        var sample = new HostLoadSample
        {
            Source = source,
            SampledAt = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero),
            IntervalSeconds = 5,
            CpuPercent = 1,
        };
        return new HostLoadIngestBatch("local", null, new HostLoadHistoryPage(1, source, [sample], [], null, false, true));
    }

    internal sealed class IngestStore : IHostLoadIngestStore
    {
        private readonly InMemoryRows<HostLoadSampleIdentity> _identities;
        private readonly List<Action> _writes = [];

        public InMemoryRows<HostLoadIngestCursor> Cursors { get; }
        public InMemoryRows<HostLoadSampleRecord> Samples { get; }

        public IngestStore(InMemoryUnitOfWork unit)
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
}
