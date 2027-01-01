using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// GitHub #237: every <c>TeamHome:Flows:SweepSeconds</c>, as the <c>flows</c> system viewer, classifies new PRs under review and cards
/// being built into their flows, re-reads PR labels, records agent architecture reviews and refreshes every active change's strip
/// (<see cref="FlowService.SweepAsync"/>).
/// </summary>
public sealed class FlowHostedService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<TeamHomeSettings> settings,
    TimeProvider time,
    ILogger<FlowHostedService> logger) : BackgroundService
{
    public const string Actor = "flows";
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(50);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var flows = settings.CurrentValue.Flows;
                if (flows.Enabled)
                {
                    try
                    {
                        await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
                        using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(FlowHostedService));
                        var touched = await scope.ServiceProvider.GetRequiredService<FlowService>().SweepAsync(stoppingToken);
                        logger.LogDebug("The flow sweep touched {Count} change(s)", touched);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "The flow sweep failed");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(flows.SweepSeconds, 10, 3_600)), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
