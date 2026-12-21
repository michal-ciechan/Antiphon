using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class WorkspaceDiskAlertIntakeTests
{
    [Test]
    public async Task pending_crossing_keeps_its_id_after_restart()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var (host, peer, time, _, bus, unusedPoller) = await HostStatsPollServiceTests.SetupAsync();
        using (unusedPoller)
        await using (host)
        await using (peer)
        {
            var router = new RecordingRouter();
            await using var services = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseNpgsql(database.ConnectionString,
                    postgres => postgres.SetPostgresVersion(16, 0)))
                .AddScoped<IAlertStore, AlertStore>()
                .AddScoped<IUnitOfWork, EfUnitOfWork>()
                .AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>()
                .AddScoped<AlertService>()
                .AddSingleton(Options.Create(new AlertsSettings()))
                .AddSingleton<IAlertRouter>(router)
                .AddSingleton<IEventBus>(bus)
                .AddSingleton<TimeProvider>(time)
                .AddLogging()
                .BuildServiceProvider();
            var diskSettings = Options.Create(new WorkspaceDiskAlarmSettings
            {
                Runners = new() { [host.AllowedRunnerId] = "/work" },
            });

            var sample = HostStatsCacheTests.Sample(at: time.GetUtcNow());
            sample = sample with { Current = sample.Current! with { Disks = [new("/work", 140L << 30, 1000L << 30)] } };
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.HostStats
                ? HostStatsPollServiceTests.Reply(frame, sample) : null;

            using (var poller = Restart())
                await poller.TickOnceAsync(ct);
            var original = router.Attempts.ShouldHaveSingleItem();

            router.Accept = true;
            time.Advance(TimeSpan.FromMinutes(1));
            sample = sample with { At = time.GetUtcNow() };
            using (var poller = Restart())
                await poller.TickOnceAsync(ct);
            router.Attempts.Count.ShouldBe(2);
            router.Attempts[1].ShouldBe(original, "restart must replay the original pending crossing ID");

            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Alerts.SingleAsync(ct)).Id.ShouldBe(original);

            HostStatsPollService Restart()
            {
                var settings = Options.Create(new HostStatsSettings());
                var cache = new HostStatsCache(settings.Value, time);
                return new HostStatsPollService(host.Directory, cache, new HostStatsPollServiceTests.EmptyCounters(),
                    bus, settings, time, NullLogger<HostStatsPollService>.Instance,
                    diskPressure: new WorkspaceDiskPressure(cache, diskSettings, time),
                    scopes: services.GetRequiredService<IServiceScopeFactory>());
            }
        }
    }

    private sealed class RecordingRouter : IAlertRouter
    {
        public bool Accept { get; set; }
        public List<Guid> Attempts { get; } = [];

        public async Task RouteAsync(Guid alertId, CancellationToken ct) => _ = await TryRouteAsync(alertId, ct);

        public Task<bool> TryRouteAsync(Guid alertId, CancellationToken ct)
        {
            Attempts.Add(alertId);
            return Task.FromResult(Accept);
        }
    }
}
