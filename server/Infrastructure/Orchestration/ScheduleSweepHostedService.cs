using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// 5 s claim sweep for <see cref="ScheduleService"/> (CARD-0057 D4). Claims due rows and hands
/// them to <see cref="ScheduleFireQueue"/>; it never runs a fire.
/// </summary>
public sealed class ScheduleSweepHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ScheduleFireQueue _queue;
    private readonly IOptions<ScheduleSettings> _settings;
    private readonly ILogger<ScheduleSweepHostedService> _logger;

    public ScheduleSweepHostedService(
        IServiceScopeFactory scopeFactory,
        ScheduleFireQueue queue,
        IOptions<ScheduleSettings> settings,
        ILogger<ScheduleSweepHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _queue = queue;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // GitHub #264 slice 4: Enabled and SweepSeconds are read every tick (the settings follow the options monitor), so turning
        // schedules off or on, or changing the cadence, needs no restart.
        bool? enabled = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _settings.Value.SweepSeconds)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            var now = _settings.Value.Enabled;
            if (now != enabled)
                _logger.LogInformation(now ? "Schedules are enabled; the sweep runs." : "Schedules are disabled; the sweep is idle.");
            enabled = now;
            if (!now)
                continue;
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(ScheduleSweepHostedService));
                var schedules = scope.ServiceProvider.GetRequiredService<ScheduleService>();
                // GitHub #185: arm the event schedules the raised events match, and disable or hand over schedules whose
                // creating task finished or key was revoked, before the claim, so an armed schedule fires this tick.
                var armed = await schedules.DispatchEventsAsync(stoppingToken);
                if (armed > 0)
                    _logger.LogDebug("Armed {Count} event schedule(s)", armed);
                await schedules.ReconcileCreatorsAsync(stoppingToken);
                var claimed = await schedules.ClaimDueAsync(stoppingToken);
                if (claimed > 0)
                    _logger.LogDebug("Claimed {Count} due schedule(s); {Pending} waiting", claimed, _queue.PendingCount);
                await schedules.PruneFiresAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Schedule sweep failed");
            }
        }
    }
}
