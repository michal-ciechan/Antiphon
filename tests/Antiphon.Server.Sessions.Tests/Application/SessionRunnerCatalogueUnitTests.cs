using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Runner catalogue occupancy over an in-memory <see cref="ISessionRunnerCatalogueStore"/> (CARD-1729 Phase 9). The
/// route, configured runners and drain states stay end to end in <see cref="RunnerCatalogueTests"/>.
/// </summary>
[Category("Unit")]
public sealed class SessionRunnerCatalogueUnitTests
{
    [Test]
    public async Task Desktop_and_eligible_runners_count_occupancy_from_the_store()
    {
        var store = new Store { Desktop = 1, Sessions = { ["server2"] = 2 }, Pending = { ["server2"] = 3 } };
        var directory = new Directory { Runners = { ["server2"] = Describe("server2", eligible: true), ["laptop"] = Describe("laptop", eligible: false) } };

        var rows = await SessionRunnerCatalogue.ListAsync(directory, store, new DelegationSettings { MaxConcurrentTasks = 3 }, null, default);

        rows.Select(r => r.RunnerId).ShouldBe([RunnerPlatformWire.DesktopId, "server2", "laptop"]);
        rows[0].Capacity.ShouldBe(3);
        rows[0].Occupied.ShouldBe(1);
        rows[1].Capacity.ShouldBe(6);
        rows[1].Occupied.ShouldBe(5, "live sessions plus queued remote work");
        rows[2].Occupied.ShouldBeNull();
        store.Asked.ShouldBe(["desktop", "sessions:server2", "pending:server2"], "an ineligible runner is never counted");
    }

    [Test]
    public async Task Without_a_store_no_occupancy_is_read()
    {
        var directory = new Directory { Runners = { ["server2"] = Describe("server2", eligible: true) } };

        var rows = await SessionRunnerCatalogue.ListAsync(directory, null, new DelegationSettings(), null, default);

        rows.ShouldAllBe(r => r.Occupied == null);
        rows[1].Capacity.ShouldBeNull();
    }

    private static RunnerDescriptor Describe(string id, bool eligible) =>
        new(id, id, "linux", null, eligible, eligible, !eligible, 6, null);

    private sealed class Store : ISessionRunnerCatalogueStore
    {
        public int Desktop;
        public Dictionary<string, int> Sessions { get; } = [];
        public Dictionary<string, int> Pending { get; } = [];
        public List<string> Asked { get; } = [];

        public Task<int> CountDesktopOccupiedAsync(CancellationToken ct)
        {
            Asked.Add("desktop");
            return Task.FromResult(Desktop);
        }

        public Task<int> CountRunnerSessionsAsync(string runnerId, CancellationToken ct)
        {
            Asked.Add("sessions:" + runnerId);
            return Task.FromResult(Sessions.GetValueOrDefault(runnerId));
        }

        public Task<int> CountRunnerPendingAsync(string runnerId, CancellationToken ct)
        {
            Asked.Add("pending:" + runnerId);
            return Task.FromResult(Pending.GetValueOrDefault(runnerId));
        }
    }

    private sealed class Directory : IPhoneHomeRunnerDirectory
    {
        public Dictionary<string, RunnerDescriptor> Runners { get; } = [];
        public IReadOnlyList<string> KnownRunnerIds => [.. Runners.Keys];
        public DateTimeOffset CodexCliEvidenceNow => DateTimeOffset.UnixEpoch;

        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => Task.FromResult(runnerId is null
            ? new RunnerDescriptor("desktop", "Desktop", "windows", null, true, true, false, null, null)
            : Runners.GetValueOrDefault(runnerId));

        public int? DeclaredCapacity(string runnerId) => Runners.GetValueOrDefault(runnerId)?.Capacity;

        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
        public PhoneHomeRunnerStatusDto Status(string runnerId) => throw new NotSupportedException();
        public void ApplyState(string runnerId, RunnerState state) => throw new NotSupportedException();
        public int? KnownLiveSessionCount(string runnerId) => throw new NotSupportedException();
        public IPhoneHomeRunnerClient? TryGetLiveClient(string runnerId) => throw new NotSupportedException();
    }
}
