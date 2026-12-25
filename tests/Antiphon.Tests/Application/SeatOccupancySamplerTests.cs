using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.SeatOccupancySamplerPostgresTests;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SeatOccupancySamplerTests
{
    private static readonly DateTime Now = new(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C1079_Unavailable_inventory_writes_a_sample_without_seats()
    {
        var rig = Rig.SeedRemote(listThrows: true);
        await rig.SampleAsync();

        var server2 = rig.Samples.Snapshot().Single(r => r.HostId == "server2");
        server2.InventoryState.ShouldBe("unavailable");
        server2.InventoryReason.ShouldNotBeNullOrWhiteSpace();
        server2.Sessions.ShouldBe(3);
        server2.InFlight.ShouldBe(4);
        server2.DispatchedWorking.ShouldBe(1);
        server2.IdleSeats.ShouldBe(2);
        server2.OrphanSlots.ShouldBe(0);

        var observed = rig.State.Current.Hosts.Single(h => h.HostId == "server2");
        observed.Seats.Count.ShouldBe(0);
        observed.InventoryState.ShouldBe("unavailable");
    }

    [Test]
    public async Task C1101_Unavailable_inventory_reason_is_error_without_the_exception_text()
    {
        const string leaked = "runner down: token=super-secret-value";
        var rig = Rig.SeedRemote(listThrows: false);
        rig.Client.ListError = new InvalidOperationException(leaked);
        await rig.SampleAsync();

        var server2 = rig.Samples.Snapshot().Single(r => r.HostId == "server2");
        server2.InventoryState.ShouldBe("unavailable");
        server2.InventoryReason.ShouldBe("error");
        server2.InventoryReason!.ShouldNotContain("super-secret");
        server2.InventoryReason.ShouldNotContain("runner down");

        var observed = rig.State.Current.Hosts.Single(h => h.HostId == "server2");
        observed.InventoryReason.ShouldBe("error");
        observed.InventoryReason!.ShouldNotContain("super-secret");
    }

    [Test]
    public async Task C1101_Inventory_timeout_reason_is_timeout_without_the_exception_text()
    {
        const string leaked = "timed out talking to secret-host.internal";
        var rig = Rig.SeedRemote(listThrows: false);
        rig.Client.ListError = new OperationCanceledException(leaked);
        await rig.SampleAsync();

        var server2 = rig.Samples.Snapshot().Single(r => r.HostId == "server2");
        server2.InventoryState.ShouldBe("unavailable");
        server2.InventoryReason.ShouldBe("timeout");
        server2.InventoryReason!.ShouldNotContain("secret-host");

        var observed = rig.State.Current.Hosts.Single(h => h.HostId == "server2");
        observed.InventoryReason.ShouldBe("timeout");
        observed.InventoryReason!.ShouldNotContain("secret-host");
    }

    [Test]
    public async Task C1111_Disconnected_phone_home_reason_is_unavailable_phone_home()
    {
        var rig = Rig.SeedRemote(listThrows: false);
        var directory = new PhoneHomeRunnerDirectory(
            rig.Client,
            Options.Create(new PhoneHomeRunnerSettings { Enabled = false }),
            new UnusedScopes(),
            rig.Clock);
        var inventory = await directory.GetInventoryAsync("server2", CancellationToken.None);
        var unavailable = inventory.ShouldBeOfType<RunnerInventory.Unavailable>();
        unavailable.Reason.ShouldBe(RunnerInventoryReasons.PhoneHomeUnavailable);

        await rig.SampleAsync(new FixedInventoryDirectory(rig.Client, inventory));

        var server2 = rig.Samples.Snapshot().Single(r => r.HostId == "server2");
        server2.InventoryState.ShouldBe("unavailable");
        server2.InventoryReason.ShouldBe("unavailable: phone-home");
        server2.InventoryReason.ShouldNotBe(RunnerInventoryReasons.PhoneHomeUnavailable);

        var observed = rig.State.Current.Hosts.Single(h => h.HostId == "server2");
        observed.InventoryReason.ShouldBe("unavailable: phone-home");
        observed.Seats.Count.ShouldBe(0);
    }

    [Test]
    public async Task C1079_Prune_removes_samples_older_than_retention()
    {
        var rig = new Rig();
        var agedOut = Guid.NewGuid();
        var kept = Guid.NewGuid();
        rig.Samples.Insert(Sample(agedOut, Now.AddDays(-15)));
        rig.Samples.Insert(Sample(kept, Now.AddDays(-13)));

        await rig.SampleAsync();

        var rows = rig.Samples.Snapshot();
        rows.ShouldNotContain(r => r.Id == agedOut);
        rows.ShouldContain(r => r.Id == kept);
        rows.Count(r => r.Id != kept).ShouldBe(2);
        rows.ShouldContain(r => r.HostId == "local" && r.SampledAt == Now);
        rows.ShouldContain(r => r.HostId == "server2" && r.SampledAt == Now);
    }

    private static HostOccupancySample Sample(Guid id, DateTime at) => new()
    {
        Id = id,
        HostId = "archive",
        SampledAt = at,
        InventoryState = "listed",
    };

    private sealed class Rig
    {
        private readonly InMemoryUnitOfWork _unit = new InMemoryDatabase().OpenUnitOfWork();
        private readonly SamplerStoreFake _store;
        private readonly SingleRunnerDirectory _directory;
        public FakeTimeProvider Clock { get; } = new(Now);
        public SeatOccupancyState State { get; } = new();
        public ListingClient Client { get; } = new();
        public InMemoryRows<HostOccupancySample> Samples => _store.Samples;

        public Rig()
        {
            _store = new SamplerStoreFake(_unit);
            _directory = new SingleRunnerDirectory(Client, remoteRunnerId: "server2");
        }

        public static Rig SeedRemote(bool listThrows)
        {
            var rig = new Rig();
            if (listThrows)
                rig.Client.ListError = new InvalidOperationException("runner down");

            var startedAt = Now.AddHours(-3);
            var activeTask = new SeatBoundTask(Guid.NewGuid(), AgentTaskStatus.Working,
                1, AgentTaskRole.Code, null, null, null, null);
            rig._store.Sessions.AddRange(Enumerable.Range(0, 3)
                .Select(_ => new SeatDesktopSession(Guid.NewGuid(), startedAt)));
            foreach (var session in rig._store.Sessions)
                rig._store.Desktop[session.Id] = new SeatDesktopRow(true, "Running", null, null, null, false, false);
            rig._store.Desktop[rig._store.Sessions[0].Id] =
                new SeatDesktopRow(true, "Running", activeTask.Id, activeTask, null, false, false);
            rig._store.PendingLaunches = 1;
            rig._store.DispatchedWorking = 1;
            return rig;
        }

        public Task SampleAsync(ISessionRunnerDirectory? inventory = null)
        {
            var budgets = new HostBudgetService(new InMemoryHostBudgetStore(_unit), _unit,
                new InMemoryAdvisoryLocks(_unit), _directory,
                Options.Create(new DelegationSettings { MaxConcurrentTasks = 4 }), Clock);
            var sampler = new SeatOccupancySampler(_store, _unit, new InMemorySetBasedWriter(_unit.Database),
                inventory ?? _directory, budgets, State, Options.Create(new AttentionSettings()), Clock,
                NullLogger<SeatOccupancySampler>.Instance);
            return sampler.SampleOnceAsync(CancellationToken.None);
        }
    }

    // Read projections are seeded. The PostgreSQL suite owns the joins and predicates that build them.
    private sealed class SamplerStoreFake : ISeatOccupancyStore
    {
        private readonly List<HostOccupancySample> _staged = [];

        public SamplerStoreFake(InMemoryUnitOfWork unit)
        {
            Samples = unit.Database.Table(new InMemoryRows<HostOccupancySample>(sample => sample.Id), sample => sample.Id);
            unit.Participate(Flush, _staged.Clear);
        }

        public InMemoryRows<HostOccupancySample> Samples { get; }
        public List<SeatDesktopSession> Sessions { get; } = [];
        public Dictionary<Guid, SeatDesktopRow> Desktop { get; } = [];
        public int PendingLaunches { get; set; }
        public int DispatchedWorking { get; set; }

        public Task<int> CountLocalActiveAsync(CancellationToken ct) => Task.FromResult(0);
        public Task<List<SeatDesktopSession>> ListLiveSessionsAsync(string hostId, CancellationToken ct) =>
            Task.FromResult(Sessions.ToList());
        public Task<int> CountPendingLaunchesAsync(string hostId, CancellationToken ct) =>
            Task.FromResult(PendingLaunches);
        public Task<int> CountDispatchedWorkingAsync(string hostId, CancellationToken ct) =>
            Task.FromResult(DispatchedWorking);
        public Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct) =>
            Task.FromResult(sessionIds.Where(Desktop.ContainsKey).ToDictionary(id => id, id => Desktop[id]));

        public void AddSample(HostOccupancySample sample) => _staged.Add(sample);

        private void Flush()
        {
            foreach (var sample in _staged)
                Samples.Insert(sample);
            _staged.Clear();
        }
    }
}
