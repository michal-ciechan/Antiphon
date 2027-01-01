using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.AfterMerge;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// GitHub #239: every <c>TeamHome:AfterMerge:SweepSeconds</c> (or at once when a deploy or rollback is queued), as the <c>after-merge</c>
/// system viewer, runs <see cref="AfterMergeService.SweepAsync"/>: environments from the flows, merged changes, CI deployments, reaches,
/// promotions, Antiphon deploys and health probes.
/// </summary>
public sealed class AfterMergeHostedService(
    IServiceScopeFactory scopes,
    AfterMergeSignal signal,
    IOptionsMonitor<TeamHomeSettings> settings,
    TimeProvider time,
    ILogger<AfterMergeHostedService> logger) : BackgroundService
{
    public const string Actor = "after-merge";
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(75);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var options = settings.CurrentValue.AfterMerge;
                if (options.Enabled)
                {
                    try
                    {
                        await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
                        using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(AfterMergeHostedService));
                        var result = await scope.ServiceProvider.GetRequiredService<AfterMergeService>().SweepAsync(false, stoppingToken);
                        if (result.Shipped + result.Reached + result.Promotions + result.Deploys > 0)
                            logger.LogInformation("After merge: {Shipped} shipped, {Reached} reached, {Promotions} promotion(s), {Deploys} deploy(s)",
                                result.Shipped, result.Reached, result.Promotions, result.Deploys);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "The after-merge sweep failed");
                    }
                }

                await signal.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(options.SweepSeconds, 10, 3_600)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
