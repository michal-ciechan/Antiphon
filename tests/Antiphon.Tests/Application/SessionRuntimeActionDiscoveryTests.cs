using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SessionRuntimeActionDiscoveryTests
{
    [Test]
    public async Task Idle_discovery_runs_its_backstop_without_canceling_the_signal_wait()
    {
        var store = new InMemoryRuntimeActionScanStore(new InMemoryRows<SessionRuntimeAction>(a => a.Id));
        await using var provider = new ServiceCollection()
            .AddSingleton<ISessionRuntimeActionStore>(store)
            .BuildServiceProvider();
        var time = new FakeTimeProvider();
        var coordinator = new SessionRuntimeActionCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), time,
            NullLogger<SessionRuntimeActionCoordinator>.Instance);
        using var stop = new CancellationTokenSource();
        var recording = new AsyncLocal<bool>();
        int throws = 0;
        EventHandler<FirstChanceExceptionEventArgs> observe = (_, args) =>
        {
            if (recording.Value && args.Exception is OperationCanceledException)
                Interlocked.Increment(ref throws);
        };
        AppDomain.CurrentDomain.FirstChanceException += observe;
        recording.Value = true;
        var run = coordinator.RunAsync(stop.Token);
        try
        {
            for (int step = 0; store.DiscoveryReads < 4 && step < 100; step++)
            {
                time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(10);
            }
            store.DiscoveryReads.ShouldBeGreaterThanOrEqualTo(4, "the idle worker still executes its discovery query");
            Volatile.Read(ref throws).ShouldBe(0, "the backstop and a pending signal can coexist");
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observe;
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task Debt_query_is_skipped_when_Debug_is_off()
    {
        var store = new InMemoryRuntimeActionScanStore(new InMemoryRows<SessionRuntimeAction>(a => a.Id));
        await using var provider = new ServiceCollection()
            .AddSingleton<ISessionRuntimeActionStore>(store)
            .AddScoped<IUnitOfWork>(_ => new InMemoryDatabase().OpenUnitOfWork())
            .BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var quiet = new SessionRuntimeActionCoordinator(scopes, TimeProvider.System,
            NullLogger<SessionRuntimeActionCoordinator>.Instance);
        var debug = new SessionRuntimeActionCoordinator(scopes, TimeProvider.System,
            new TestHelpers.RecordingLogger<SessionRuntimeActionCoordinator>());
        var sessionId = Guid.NewGuid();

        (await quiet.DrainPageAsync(sessionId, default)).ShouldBeFalse();
        store.DebtReads.ShouldBe(0);
        (await debug.DrainPageAsync(sessionId, default)).ShouldBeFalse();
        store.DebtReads.ShouldBe(2, "Debug observes debt at the start and end of a drain");
    }
}
