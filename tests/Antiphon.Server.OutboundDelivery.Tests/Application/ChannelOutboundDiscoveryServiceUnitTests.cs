using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ChannelOutboundDiscoveryService"/>'s keyset cursors over an in-memory
/// <see cref="IChannelOutboundDiscoveryStore"/> resolved from the tick's scope (CARD-1729 Phase 9): a disabled tick opens
/// no scope; each page asks for the configured page size after the last row examined (a failed discovery still advances
/// the cursor); an empty page wraps that cursor to the beginning on the next tick. The dispatcher is absent here, so
/// every discovery fails and is logged; the discovery behaviour stays in ChannelOutboundDiscoveryTests on PostgreSQL.
/// Phase9ChannelOutboundDiscoveryStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ChannelOutboundDiscoveryServiceUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_disabled_tick_opens_no_scope()
    {
        var store = new FakeStore();
        await using var provider = Provider(store);

        (await Service(provider, enabled: false).TickAsync(default)).ShouldBe(0);

        store.Calls.ShouldBeEmpty();
        store.Scopes.ShouldBe(0);
    }

    [Test]
    public async Task Pages_follow_the_cursor_and_an_empty_page_wraps_it()
    {
        var first = new SessionQueuedMessage { Id = Guid.NewGuid(), CreatedAt = At };
        var second = new SessionQueuedMessage { Id = Guid.NewGuid(), CreatedAt = At.AddSeconds(1) };
        var root = new ChannelOutboundDelivery { Id = Guid.NewGuid(), CreatedAt = At.AddSeconds(2) };
        var store = new FakeStore();
        store.SourcePages.Enqueue([first, second]);
        store.RootPages.Enqueue([root]);
        await using var provider = Provider(store);
        var service = Service(provider, enabled: true);

        (await service.TickAsync(default)).ShouldBe(2);
        service.RootsExaminedLastTick.ShouldBe(1);
        store.Calls.ShouldBe([
            ("sources", null, Guid.Empty, 7), ("sources", second.CreatedAt, second.Id, 7),
            ("roots", null, Guid.Empty, 7), ("roots", root.CreatedAt, root.Id, 7)]);
        store.Scopes.ShouldBe(1);

        store.Calls.Clear();
        (await service.TickAsync(default)).ShouldBe(0);
        store.Calls.Select(c => c.AfterCreatedAt).ShouldBe([null, null]);
    }

    private static ServiceProvider Provider(FakeStore store)
    {
        var services = new ServiceCollection();
        services.AddScoped<IChannelOutboundDiscoveryStore>(_ =>
        {
            store.Scopes++;
            return store;
        });
        return services.BuildServiceProvider();
    }

    private static ChannelOutboundDiscoveryService Service(ServiceProvider provider, bool enabled) => new(
        provider.GetRequiredService<IServiceScopeFactory>(), null!,
        Options.Create(new ChannelOutboundSettings { UnifiedRecoveryEnabled = enabled, PageSize = 7, MaximumPages = 3 }),
        NullLogger<ChannelOutboundDiscoveryService>.Instance);

    private sealed class FakeStore : IChannelOutboundDiscoveryStore
    {
        public Queue<List<SessionQueuedMessage>> SourcePages { get; } = new();
        public Queue<List<ChannelOutboundDelivery>> RootPages { get; } = new();
        public List<(string Kind, DateTime? AfterCreatedAt, Guid AfterId, int Take)> Calls { get; } = [];
        public int Scopes { get; set; }

        public Task<List<SessionQueuedMessage>> ListSourcesAsync(DateTime? afterCreatedAt, Guid afterId, int take,
            CancellationToken ct)
        {
            Calls.Add(("sources", afterCreatedAt, afterId, take));
            return Task.FromResult(SourcePages.TryDequeue(out var page) ? page : []);
        }

        public Task<List<ChannelOutboundDelivery>> ListOpenRootsAsync(DateTime? afterCreatedAt, Guid afterId, int take,
            CancellationToken ct)
        {
            Calls.Add(("roots", afterCreatedAt, afterId, take));
            return Task.FromResult(RootPages.TryDequeue(out var page) ? page : []);
        }
    }
}
