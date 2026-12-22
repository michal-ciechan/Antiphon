using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Supervision;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0143 off-switch cases that open no <see cref="ISubscriptionUsageMonitorStore"/> scope (CARD-1729 Phase 9). The
/// live-session sweep and the standing Codex ledger stay on PostgreSQL in <see cref="SubscriptionUsageMonitorTests"/>.
/// </summary>
[Category("Unit")]
public sealed class SubscriptionUsageMonitorUnitTests
{
    [Test]
    public void Disabled_by_default()
    {
        var settings = new SubscriptionUsageMonitoringSettings();
        settings.Enabled.ShouldBeFalse();
        settings.IntervalMinutes.ShouldBe(30);
        settings.IncludeDegradedProviders.ShouldBeFalse();
        settings.MinPollIntervalMinutes.ShouldBe(25);
        settings.MaxSessionsPerSweep.ShouldBe(10);
        settings.PerSessionTimeoutSeconds.ShouldBe(20);
        settings.PanelTimeoutSeconds.ShouldBe(5);
        settings.OverlaySettleMs.ShouldBe(400);
        settings.ConsecutiveFailuresBeforeIncident.ShouldBe(3);
    }

    [Test]
    public async Task The_hosted_service_exits_without_ticking_when_disabled()
    {
        var factory = new CountingScopeFactory();
        var hosted = new SubscriptionUsageMonitorHostedService(
            factory,
            Options.Create(new SubscriptionUsageMonitoringSettings()),
            NullLogger<SubscriptionUsageMonitorHostedService>.Instance);

        await ((IHostedService)hosted).StartAsync(CancellationToken.None);
        await ((IHostedService)hosted).StopAsync(CancellationToken.None);

        factory.CreateCount.ShouldBe(0);
    }

    [Test]
    public async Task A_disabled_live_sweep_opens_no_store_scope()
    {
        var factory = new CountingScopeFactory();
        var service = new SubscriptionUsageMonitorService(factory, null!, null!,
            Options.Create(new SubscriptionUsageMonitoringSettings()), TimeProvider.System,
            NullLogger<SubscriptionUsageMonitorService>.Instance);

        (await service.SweepLiveSessionsAsync(CancellationToken.None)).ShouldBe(0);
        factory.CreateCount.ShouldBe(0);
    }

    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        public int CreateCount;

        public IServiceScope CreateScope()
        {
            CreateCount++;
            throw new InvalidOperationException("scope should not be created when disabled");
        }
    }
}
