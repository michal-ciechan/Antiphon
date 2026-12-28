using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Stale Working discovery and reconciliation over the in-memory <see cref="IStaleWorkingTranscriptStore"/> (CARD-1729
/// Phase 9). No probe is admitted (zero workers), so only the directory and cursors move; the probe, wakeup and
/// shutdown bindings stay on PostgreSQL in <see cref="StaleWorkingTranscriptWatchdogTests"/>.
/// </summary>
[Category("Unit")]
public sealed class StaleWorkingTranscriptRecoveryUnitTests
{
    private static readonly DateTime Started = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Discovery_tracks_only_local_running_working_sessions_and_pages_by_id()
    {
        var store = new InMemoryStaleWorkingTranscriptStore();
        var ids = Enumerable.Range(1, 3).Select(i => Guid.Parse($"00000000-0000-0000-0000-{i:D12}")).ToArray();
        foreach (var id in ids)
            store.Rows.Add(Row(id));
        store.Rows.Add(Row(Guid.Parse("00000000-0000-0000-0000-000000000009")) with { RunnerId = "server2" });
        store.Working.UnionWith([ids[0], ids[2], Guid.Parse("00000000-0000-0000-0000-000000000009")]);
        await using var recovery = Create(store, pageSize: 2);

        await recovery.TickAsync(CancellationToken.None);
        recovery.Observe().Directory.Select(e => e.SessionId).ShouldBe([ids[0]]);
        recovery.Observe().DiscoveredThisPass.ShouldBe(2);

        await recovery.TickAsync(CancellationToken.None);
        recovery.Observe().Directory.Select(e => e.SessionId).ShouldBe([ids[0], ids[2]], ignoreOrder: true);
        store.DiscoveryCursors.ShouldBe([null, ids[1]], "a full page keeps the cursor; a short page resets it");

        await recovery.TickAsync(CancellationToken.None);
        store.DiscoveryCursors[^1].ShouldBeNull();
    }

    [Test]
    public async Task Reconciliation_drops_gone_remote_or_idle_sessions_and_keeps_working_ones()
    {
        var store = new InMemoryStaleWorkingTranscriptStore();
        var keep = Row(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var idle = Row(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var moved = Row(Guid.Parse("00000000-0000-0000-0000-000000000003"));
        var gone = Row(Guid.Parse("00000000-0000-0000-0000-000000000004"));
        store.Rows.AddRange([keep, idle, moved, gone]);
        store.Working.UnionWith([keep.Id, idle.Id, moved.Id, gone.Id]);
        await using var recovery = Create(store, pageSize: 128);
        await recovery.TickAsync(CancellationToken.None);
        recovery.Observe().Directory.Length.ShouldBe(4);

        store.Working.Remove(idle.Id);
        store.Rows.Remove(gone);
        store.Rows[store.Rows.IndexOf(moved)] = moved with { RunnerCwd = "/work" };
        await recovery.TickAsync(CancellationToken.None);

        recovery.Observe().ReconciledThisPass.ShouldBe(4);
        recovery.Observe().Directory.Select(e => e.SessionId).ShouldBe([keep.Id]);
    }

    private static StaleWorkingOwnerRow Row(Guid id) => new(id, Started, SessionStatus.Running, null, null, null);

    private static StaleWorkingTranscriptRecovery Create(IStaleWorkingTranscriptStore store, int pageSize)
    {
        var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        return new StaleWorkingTranscriptRecovery(services.GetRequiredService<IServiceScopeFactory>(), null!, null!,
            Options.Create(new StaleWorkingTranscriptSettings { PageSize = pageSize, MaxConcurrentProbes = 0 }),
            TimeProvider.System, NullLogger<StaleWorkingTranscriptRecovery>.Instance);
    }
}
