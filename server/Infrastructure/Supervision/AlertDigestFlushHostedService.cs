using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Supervision;

/// <summary>Drains due alert digests to their sinks (see AlertDigestFlusher) and prunes old alerts.</summary>
public sealed class AlertDigestFlushHostedService : BackgroundService
{
    private static readonly TimeSpan PrunePeriod = TimeSpan.FromHours(6);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AlertsSettings _settings;
    private readonly ILogger<AlertDigestFlushHostedService> _logger;
    private DateTime _lastPruneUtc = DateTime.MinValue;

    public AlertDigestFlushHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<AlertsSettings> settings,
        ILogger<AlertDigestFlushHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.RoutingEnabled)
        {
            _logger.LogInformation("Alert routing disabled by configuration");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, _settings.FlushTickSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<AlertDigestFlusher>().FlushDueAsync(stoppingToken);

                    if (DateTime.UtcNow - _lastPruneUtc >= PrunePeriod)
                    {
                        _lastPruneUtc = DateTime.UtcNow;
                        var cutoff = DateTime.UtcNow.AddDays(-_settings.AlertRetentionDays);
                        var pruned = await SweepAsync(scope.ServiceProvider, cutoff, stoppingToken);
                        if (pruned > 0)
                            _logger.LogInformation("Pruned {Count} alert(s) past retention", pruned);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Alert digest flush failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    internal static Task<int> SweepAsync(IServiceProvider services, DateTime cutoff, CancellationToken ct) =>
        PruneExpiredAsync(services.GetRequiredService<AppDbContext>(), cutoff, ct);

    internal static async Task<int> PruneExpiredAsync(AppDbContext db, DateTime cutoff, CancellationToken ct)
    {
        var candidates = await StandingRecoveryQuery.ListAsync(db, ct);
        var active = candidates.Select(c => StandingRecovery.Current(c.Agent, c.State)?.AlertKey)
            .OfType<string>().ToArray();
        return await PendingNotesAgedQuery.Prunable(db, db.Alerts).Where(alert => alert.CreatedAt < cutoff
            && !active.Contains(alert.DedupKey)
            && !db.WorkspaceDiskAlertStates.Any(state => state.PendingAlertId == alert.Id)).ExecuteDeleteAsync(ct);
    }
}
