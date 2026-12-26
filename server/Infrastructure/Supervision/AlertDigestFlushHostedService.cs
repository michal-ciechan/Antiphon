using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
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

    private const string LateTranscript = "late-transcript";

    internal static async Task<int> SweepAsync(IServiceProvider services, DateTime cutoff, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var pruned = await PruneExpiredAsync(db, cutoff, ct);

        // CARD-2748. One indexed tail lookup per ended session. Exclude only the known
        // CARD-2747 incident. The session id doubles as this warning's durable alert id.
        var known = Guid.Parse("b2f1a869-9bc5-4974-b8ae-53686448fd20");
        var late = await db.AgentSessions
            .Where(s => s.EndedAt != null && s.Id != known && !db.Alerts.Any(a => a.Id == s.Id))
            .Where(s => db.TranscriptEntries.Where(t => t.AgentSessionId == s.Id)
                .OrderByDescending(t => t.Sequence).Select(t => (DateTime?)t.CreatedAt).FirstOrDefault()
                > s.EndedAt!.Value.AddHours(1))
            .Select(s => s.Id).ToListAsync(ct);
        foreach (var id in late)
            await services.GetRequiredService<IAlertService>().TryRaiseAsync(id, new AlertRaise(
                AlertSeverity.Warning, LateTranscript, "Transcript grew after session ended",
                $"Session {id} received a transcript row more than one hour after it ended. Check for replayed records.",
                $"{LateTranscript}:{id}", SessionId: id), ct);
        return pruned;
    }

    internal static async Task<int> PruneExpiredAsync(AppDbContext db, DateTime cutoff, CancellationToken ct)
    {
        var candidates = await StandingRecoveryQuery.ListAsync(db, ct);
        var active = candidates.Select(c => StandingRecovery.Current(c.Agent, c.State)?.AlertKey)
            .OfType<string>().ToArray();
        return await PendingNotesAgedQuery.Prunable(db, db.Alerts).Where(alert => alert.CreatedAt < cutoff
            && !active.Contains(alert.DedupKey)
            && (alert.Source != LateTranscript || !db.AgentSessions.Any(s => s.Id == alert.SessionId))
            && !db.WorkspaceDiskAlertStates.Any(state => state.PendingAlertId == alert.Id)).ExecuteDeleteAsync(ct);
    }
}
