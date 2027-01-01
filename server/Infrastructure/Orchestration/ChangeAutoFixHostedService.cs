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
/// GitHub #236: every <see cref="Interval"/>, as the <c>auto-fix</c> system viewer, links PRs reviewed in the last
/// <see cref="LinkDays"/> days to the agent task or card that built their branch, then runs the "Send agent to fix" repo rule
/// (<c>Review:Polling:Repos[].AutoFix</c>) when a repo has one.
/// </summary>
public sealed class ChangeAutoFixHostedService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<ReviewPollingSettings> polling,
    TimeProvider time,
    ILogger<ChangeAutoFixHostedService> logger) : BackgroundService
{
    public const string Actor = "auto-fix";
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(90);
    internal const int LinkDays = 14;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(45);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
                    using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(ChangeAutoFixHostedService));
                    var changes = scope.ServiceProvider.GetRequiredService<ChangeService>();
                    var linked = await changes.LinkRecentAsync(LinkDays, stoppingToken);
                    if (linked > 0)
                        logger.LogInformation("Linked {Count} pull request(s) to the agent work that built them", linked);
                    if (polling.CurrentValue.Repos.Any(r => r.AutoFix.Enabled))
                    {
                        var started = await changes.RunAutoFixPassAsync(stoppingToken);
                        if (started > 0)
                            logger.LogInformation("Auto-fix started {Count} fix(es)", started);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Change link and auto-fix pass failed");
                }

                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
