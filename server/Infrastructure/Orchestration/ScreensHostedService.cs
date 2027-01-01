using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// GitHub #238: every <c>TeamHome:Screens:SweepSeconds</c>, as the <c>screens</c> system viewer, queues screens runs for new PR heads
/// (<see cref="ScreensService.SweepAsync"/>) and then works the queue one run at a time (<see cref="ScreensService.WorkAsync"/>) until
/// it is empty. A run can take minutes (two Storybook builds); the next sweep waits for it.
/// </summary>
public sealed class ScreensHostedService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<TeamHomeSettings> settings,
    TimeProvider time,
    ILogger<ScreensHostedService> logger) : BackgroundService
{
    public const string Actor = "screens";
    private const int MaxRunsPerTick = 5;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(70);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var screens = settings.CurrentValue.Screens;
                if (screens.Enabled)
                {
                    try
                    {
                        await using (var scope = ReviewSystemViewer.CreateScope(scopes, Actor))
                        {
                            using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(ScreensHostedService));
                            var queued = await scope.ServiceProvider.GetRequiredService<ScreensService>().SweepAsync(stoppingToken);
                            if (queued > 0)
                                logger.LogInformation("The screens sweep queued {Count} run(s)", queued);
                        }

                        for (var i = 0; i < MaxRunsPerTick && !stoppingToken.IsCancellationRequested; i++)
                        {
                            await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
                            if (await scope.ServiceProvider.GetRequiredService<ScreensService>().WorkAsync(stoppingToken) is null)
                                break;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "The screens sweep failed");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(screens.SweepSeconds, 10, 3_600)), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
