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
        var store = new InMemoryHostLoadIngestStore(unit);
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
}
