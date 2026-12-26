using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="HostStatsAntiphonCounters.ReadAsync"/> over an in-memory <see cref="IHostStatsCountersStore"/> (CARD-1729
/// Phase 9): each read resolves the store from its own scope and groups exactly the rows read. HostStatsAntiphonCountersTests
/// keeps the grouping cases; Phase9HostStatsCountersStoreTests covers the open-task query on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class HostStatsAntiphonCountersUnitTests
{
    [Test]
    public async Task Each_read_opens_a_scope_and_groups_the_rows_the_store_returned()
    {
        var store = new FakeStore();
        store.Rows.AddRange([
            new HostStatsTaskRow(AgentTaskRole.Code, AgentKind.ClaudeCode, null, AgentTaskStatus.Working, false, true, Guid.NewGuid()),
            new HostStatsTaskRow(AgentTaskRole.Review, AgentKind.Codex, "server2", AgentTaskStatus.Dispatched, false, false, null, PendingMirror: true),
            new HostStatsTaskRow(AgentTaskRole.Code, AgentKind.Codex, "server2", AgentTaskStatus.Queued, true, false),
        ]);
        var scopes = 0;
        var services = new ServiceCollection();
        services.AddScoped<IHostStatsCountersStore>(_ =>
        {
            scopes++;
            return store;
        });
        await using var provider = services.BuildServiceProvider();
        var counters = new HostStatsAntiphonCounters(provider.GetRequiredService<IServiceScopeFactory>());

        var first = await counters.ReadAsync(default);
        await counters.ReadAsync(default);

        scopes.ShouldBe(2);
        store.Reads.ShouldBe(2);
        first.Keys.Order(StringComparer.Ordinal).ShouldBe(["desktop", "server2"]);
        first["desktop"].TasksInFlight.ShouldBe(1);
        first["desktop"].LandsPending.ShouldBe(1);
        first["server2"].TasksInFlight.ShouldBe(1);
        first["server2"].Queued.ShouldBe(1);
        first["server2"].Held.ShouldBe(1);
        first["server2"].PendingLaunches.ShouldBe(1);
        first["server2"].PendingMirrors.ShouldBe(1);
    }

    private sealed class FakeStore : IHostStatsCountersStore
    {
        public List<HostStatsTaskRow> Rows { get; } = [];
        public int Reads { get; private set; }

        public Task<List<HostStatsTaskRow>> ListOpenTaskRowsAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Rows.ToList());
        }
    }
}
