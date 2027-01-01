using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Agents;

public sealed class WatchdogHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly WatchdogSettings _settings;
    private readonly ILogger<WatchdogHostedService> _logger;
    private readonly FailureStreak _failures;

    public WatchdogHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<WatchdogSettings> settings,
        ILogger<WatchdogHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _logger = logger;
        _failures = new FailureStreak(timeProvider);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.Enabled)
        {
            _logger.LogInformation("Watchdog disabled by configuration");
            return;
        }

        var interval = TimeSpan.FromMilliseconds(Math.Max(100, _settings.ScanIntervalMs));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(WatchdogHostedService));
                var watchdog = scope.ServiceProvider.GetRequiredService<WatchdogService>();
                await watchdog.ScanAsync(stoppingToken);
                if (_failures.Succeed() is > 0 and var failed)
                    _logger.LogInformation("Watchdog scan recovered after {Failures} consecutive failures", failed);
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
                        _logger.LogWarning(ex, "Watchdog scan failed");
                        break;
                    case FailureStreakLog.Summary:
                        _logger.LogWarning("Watchdog scan still failing: {Failures} consecutive failures, last {Reason}",
                            _failures.Failures, _failures.LastReason);
                        break;
                    default:
                        _logger.LogDebug("Watchdog scan failed again ({Failures} consecutive): {Reason}",
                            _failures.Failures, _failures.LastReason);
                        break;
                }
            }
        }
    }
}
