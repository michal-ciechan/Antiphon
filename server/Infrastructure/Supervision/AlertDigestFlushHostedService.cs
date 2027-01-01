using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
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
                    using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(AlertDigestFlushHostedService));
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
    private const int SingleWarningLimit = 3;

    internal static async Task<int> SweepAsync(IServiceProvider services, DateTime cutoff, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var pruned = await PruneExpiredAsync(db, cutoff, ct);

        // CARD-2748. One indexed tail lookup per ended session: the highest sequence, then
        // its CreatedAt, which is the arrival. An arrival in the last 24 hours and more than
        // an hour after the end warns. Older arrivals stay silent. The session id is the
        // durable alert id, so a session warns once. A sweep raises at most three of those
        // warnings; more than three become one summary naming the count and the three
        // highest sequences.
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var recent = now.AddHours(-24);
        var late = await (
            from session in db.AgentSessions
            where session.EndedAt != null && !db.Alerts.Any(alert => alert.Id == session.Id)
            let tail = db.TranscriptEntries
                .Where(entry => entry.AgentSessionId == session.Id)
                .OrderByDescending(entry => entry.Sequence)
                .Select(entry => new { entry.CreatedAt, entry.Sequence })
                .FirstOrDefault()
            where tail != null
                && tail.CreatedAt > session.EndedAt!.Value.AddHours(1)
                && tail.CreatedAt >= recent
            select new { session.Id, tail.Sequence }
        ).ToListAsync(ct);
        if (late.Count == 0)
            return pruned;

        var alerts = services.GetRequiredService<IAlertService>();
        if (late.Count <= SingleWarningLimit)
        {
            foreach (var item in late)
                await alerts.TryRaiseAsync(item.Id, Individual(item.Id), ct);
            return pruned;
        }

        var largest = late
            .OrderByDescending(item => item.Sequence)
            .ThenBy(item => item.Id)
            .Take(SingleWarningLimit)
            .Select(item => item.Id)
            .ToArray();
        foreach (var item in late)
            db.Alerts.Add(Covered(item.Id, now));
        await alerts.TryRaiseAsync(Guid.NewGuid(), Summary(late.Count, largest), ct);
        return pruned;
    }

    private static AlertRaise Individual(Guid sessionId) => new(
        AlertSeverity.Warning, LateTranscript, "Transcript grew after session ended",
        $"Session {sessionId} received a transcript row more than one hour after it ended. Check for replayed records.",
        $"{LateTranscript}:{sessionId}", SessionId: sessionId);

    private static Alert Covered(Guid sessionId, DateTime now)
    {
        var raise = Individual(sessionId);
        return new Alert
        {
            Id = sessionId,
            Severity = raise.Severity,
            Source = raise.Source,
            SessionId = sessionId,
            Title = raise.Title,
            Detail = raise.Detail,
            DedupKey = raise.DedupKey ?? $"{LateTranscript}:{sessionId}",
            CreatedAt = now,
            RoutedAt = now,
        };
    }

    private static AlertRaise Summary(int count, IReadOnlyList<Guid> largest) => new(
        AlertSeverity.Warning, LateTranscript, "Transcripts grew after sessions ended",
        $"{count} ended sessions received a transcript row more than one hour after they ended. Largest: {string.Join(", ", largest)}.",
        $"{LateTranscript}:summary:{string.Join(",", largest)}");

    internal static async Task<int> PruneExpiredAsync(AppDbContext db, DateTime cutoff, CancellationToken ct)
    {
        var candidates = await StandingRecoveryQuery.ListAsync(db, ct);
        // The first waiter can disappear long before the hold ends. Keep its one page across pruning.
        var active = candidates.SelectMany(c => StandingRecovery.Current(c.Agent, c.State) is { } problem
                ? new[] { problem.AlertKey, problem.HoldAlertKey(c.Agent.Id, "wait") } : [])
            .OfType<string>().ToArray();
        return await PendingNotesAgedQuery.Prunable(db, db.Alerts).Where(alert => alert.CreatedAt < cutoff
            && !active.Contains(alert.DedupKey)
            && (alert.Source != LateTranscript || !db.AgentSessions.Any(s => s.Id == alert.SessionId))
            && !db.WorkspaceDiskAlertStates.Any(state => state.PendingAlertId == alert.Id)).ExecuteDeleteAsync(ct);
    }
}
