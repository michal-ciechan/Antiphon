using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// GitHub #183: runs <see cref="AskService.SweepAsync"/> every <c>Asks:SweepSeconds</c>: open asks for open review gates, close the
/// ones settled elsewhere, expire and escalate, retry prompts no agent could take yet. Its scope acts as the
/// system viewer (<see cref="ReviewSystemViewer"/>), never an HTTP user.
/// </summary>
public sealed class AskSweepHostedService(
    IServiceScopeFactory scopes,
    IOptions<AskSettings> settings,
    ILogger<AskSweepHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Value.Enabled)
        {
            logger.LogInformation("Asks are disabled; the ask sweep will not run.");
            return;
        }

        // GitHub #183 grill Q8: say at startup exactly which ask and chat settings are missing or inconsistent (an external Slack
        // deployment has nobody of ours to ask).
        try
        {
            await using var check = ReviewSystemViewer.CreateScope(scopes, AskService.System);
            var problems = check.ServiceProvider.GetRequiredService<AskService>().SelfCheck();
            if (problems.Count == 0)
                logger.LogInformation("Asks self-check: the ask and chat settings are complete.");
            foreach (var problem in problems)
                logger.LogWarning("Asks self-check: {Problem}", problem);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Asks self-check failed");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.Value.SweepSeconds)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = ReviewSystemViewer.CreateScope(scopes, AskService.System);
                using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(AskSweepHostedService));
                var changes = await scope.ServiceProvider.GetRequiredService<AskService>().SweepAsync(stoppingToken);
                if (changes > 0)
                    logger.LogDebug("Ask sweep made {Count} change(s)", changes);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Ask sweep failed");
            }
        }
    }
}
