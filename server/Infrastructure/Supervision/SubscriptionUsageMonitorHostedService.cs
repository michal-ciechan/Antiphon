using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Supervision;

/// <summary>Drives the live TUI poll and the standing quota sweep on independent cadences.</summary>
public sealed class SubscriptionUsageMonitorHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<SubscriptionUsageMonitoringSettings> settings,
    ILogger<SubscriptionUsageMonitorHostedService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = settings.Value;
        if (!options.Enabled && !options.StandingCodexEnabled)
        {
            logger.LogInformation("Subscription usage monitoring disabled by configuration");
            return Task.CompletedTask;
        }

        var legacy = options.Enabled
            ? RunAsync(TimeSpan.FromMinutes(Math.Max(1, options.IntervalMinutes)), standing: false, stoppingToken)
            : Task.CompletedTask;
        var standing = options.StandingCodexEnabled
            ? RunAsync(TimeSpan.FromMinutes(1), standing: true, stoppingToken)
            : Task.CompletedTask;
        return Task.WhenAll(legacy, standing);
    }

    private async Task RunAsync(TimeSpan interval, bool standing, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            if (standing)
                await SweepAsync(standing, ct);
            while (await timer.WaitForNextTickAsync(ct))
                await SweepAsync(standing, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task SweepAsync(bool standing, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(SubscriptionUsageMonitorHostedService));
            var service = scope.ServiceProvider.GetRequiredService<SubscriptionUsageMonitorService>();
            if (standing)
                await service.SweepStandingAsync(ct);
            else
                await service.SweepLiveSessionsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (standing)
                logger.LogWarning("Standing Codex quota sweep failed ({FailureType})", ex.GetType().Name);
            else
                logger.LogWarning(ex, "Subscription usage sweep failed");
        }
    }
}
