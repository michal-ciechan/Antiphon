using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

public sealed class OrchestratorTickHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OrchestratorSettings _settings;
    private readonly ILogger<OrchestratorTickHostedService> _logger;
    private readonly FailureStreak _failures;

    public OrchestratorTickHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<OrchestratorSettings> settings,
        ILogger<OrchestratorTickHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _logger = logger;
        _failures = new FailureStreak(timeProvider);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _settings.PollIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(OrchestratorTickHostedService));
                var orchestrator = scope.ServiceProvider.GetRequiredService<OrchestratorService>();
                await orchestrator.PollTickAsync(stoppingToken);
                if (_failures.Succeed() is > 0 and var failed)
                    _logger.LogInformation("Orchestrator tick recovered after {Failures} consecutive failures", failed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // GitHub #184: an unreachable runner fails every tick; one stack per kind, then a line per window.
                switch (_failures.Fail(ex))
                {
                    case FailureStreakLog.Full:
                        _logger.LogWarning(ex, "Orchestrator tick failed");
                        break;
                    case FailureStreakLog.Summary:
                        _logger.LogWarning("Orchestrator tick still failing: {Failures} consecutive failures, last {Reason}",
                            _failures.Failures, _failures.LastReason);
                        break;
                    default:
                        _logger.LogDebug("Orchestrator tick failed again ({Failures} consecutive): {Reason}",
                            _failures.Failures, _failures.LastReason);
                        break;
                }
            }
        }
    }
}
