using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class WorkspaceDiskAlertStore(AppDbContext db, ILogger<WorkspaceDiskAlertStore> logger)
    : IWorkspaceDiskAlertStore
{
    private const int BatchSize = 16;
    private static readonly TimeSpan ClaimDuration = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyList<Alert>> CaptureAsync(WorkspaceDiskAlertObservation observation,
        DateTime now, CancellationToken ct)
    {
        var (runnerId, volumePath) = observation.Volume;
        var severities = observation.Levels.Select(level => (int)level.Payload.Severity).Order().ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '1s'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WorkspaceDiskAlertStates"
                ("RunnerId", "VolumePath", "Severity", "Version", "Thresholds", "CoalescedCount", "Attempts")
            SELECT {runnerId}, {volumePath}, severity, 0, 0, 0, 0
            FROM unnest({severities}) AS severity
            ORDER BY severity
            ON CONFLICT ("RunnerId", "VolumePath", "Severity") DO NOTHING
            """, ct);
        var states = await db.WorkspaceDiskAlertStates.FromSqlInterpolated($"""
            SELECT * FROM "WorkspaceDiskAlertStates"
            WHERE "RunnerId" = {runnerId} AND "VolumePath" = {volumePath}
            ORDER BY "Severity"
            FOR UPDATE
            """).ToListAsync(ct);

        var inserted = new List<Alert>(states.Count);
        foreach (var state in states)
        {
            if (state.LastSampleAt >= observation.CapturedAt)
                continue;

            var level = observation.Levels.Single(level => level.Payload.Severity == state.Severity);
            var crossed = (level.Thresholds & ~state.Thresholds) != 0;
            state.LastSampleAt = observation.CapturedAt;
            state.Thresholds = level.Thresholds;
            state.Version++;
            if (!crossed)
                continue;
            if (state.PendingAlertId is not null)
            {
                if (state.CoalescedCount < int.MaxValue)
                    state.CoalescedCount++;
                continue;
            }

            var alert = level.Payload;
            Alert? existing = null;
            if (level.LegacyIntakeAttempted)
            {
                // Serialize attachment of a fallback alert with the digest's routed stamp.
                existing = await db.Alerts.FromSqlInterpolated($"""
                    SELECT * FROM "Alerts" WHERE "Id" = {alert.Id} FOR UPDATE
                    """).AsNoTracking().SingleOrDefaultAsync(ct);
                if (existing?.RoutedAt is not null
                    || (level.LegacyIntakeAccepted && (state.Severity != AlertSeverity.Critical || existing is null)))
                    continue;
                alert = existing ?? alert;
            }

            state.PendingAlertId = alert.Id;
            state.PendingCreatedAt = alert.CreatedAt;
            state.PendingTitle = alert.Title;
            state.PendingDetail = alert.Detail;
            state.PendingDedupKey = alert.DedupKey;
            state.NextAttemptAt = now;
            if (existing is null)
            {
                db.Alerts.Add(alert);
                inserted.Add(alert);
            }
        }

        await db.SaveChangesAsync(ct);
        try { await transaction.CommitAsync(ct); }
        catch (Exception ex) { throw new WorkspaceDiskAlertCommitUnconfirmedException(ex); }
        return inserted;
    }

    public Task<WorkspaceDiskAlertProgress[]> ReadProgressAsync(WorkspaceDiskAlertVolume volume, CancellationToken ct) =>
        db.WorkspaceDiskAlertStates.AsNoTracking()
            .Where(state => state.RunnerId == volume.RunnerId && state.VolumePath == volume.VolumePath)
            .Select(state => new WorkspaceDiskAlertProgress(state.Severity, state.LastSampleAt, state.Thresholds,
                state.PendingAlertId))
            .ToArrayAsync(ct);

    public async Task<IReadOnlyList<WorkspaceDiskAlertClaim>> ClaimDueAsync(DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var due = await db.WorkspaceDiskAlertStates.FromSqlInterpolated($"""
            SELECT * FROM "WorkspaceDiskAlertStates"
            WHERE "PendingAlertId" IS NOT NULL AND "NextAttemptAt" <= {now}
              AND ("ClaimUntil" IS NULL OR "ClaimUntil" <= {now})
            ORDER BY "NextAttemptAt", "PendingAlertId"
            LIMIT {BatchSize}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        if (due.Count == 0)
            return [];

        var ids = due.Select(state => state.PendingAlertId!.Value).ToArray();
        var alerts = await db.Alerts.AsNoTracking().Where(alert => ids.Contains(alert.Id))
            .ToDictionaryAsync(alert => alert.Id, ct);
        var claimed = new List<WorkspaceDiskAlertClaim>(due.Count);
        var quarantined = new List<Guid>();
        foreach (var state in due)
        {
            var id = state.PendingAlertId!.Value;
            if (!alerts.TryGetValue(id, out var alert))
            {
                if (state.PendingCreatedAt is not { } createdAt || state.PendingTitle is not { } title
                    || state.PendingDedupKey is not { } dedupKey)
                {
                    state.ClaimId = null;
                    state.ClaimUntil = null;
                    state.NextAttemptAt = null;
                    quarantined.Add(id);
                    continue;
                }
                // A rollback server may have applied age retention while this ID was pending.
                // Keep the original payload and identity when restoring it.
                alert = new Alert
                {
                    Id = id, CreatedAt = createdAt, Severity = state.Severity,
                    Title = title, Detail = state.PendingDetail,
                    Source = WorkspaceDiskAlertObservation.AlertSource, DedupKey = dedupKey,
                };
                db.Alerts.Add(alert);
            }
            var claimId = Guid.NewGuid();
            state.ClaimId = claimId;
            state.ClaimUntil = now + ClaimDuration;
            state.NextAttemptAt = state.ClaimUntil;
            claimed.Add(new WorkspaceDiskAlertClaim(id, state.Severity, claimId, state.Attempts, alert.RoutedAt is not null));
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        foreach (var id in quarantined)
            logger.LogWarning("Workspace disk alert {AlertId} is quarantined: missing stored payload", id);
        return claimed;
    }

    public Task<int> SettleAsync(WorkspaceDiskAlertClaim claim, bool accepted, DateTime now, CancellationToken ct)
    {
        var owned = db.WorkspaceDiskAlertStates
            .Where(state => state.PendingAlertId == claim.AlertId && state.ClaimId == claim.ClaimId);
        if (accepted)
            return ClearPendingAsync(owned, ct);

        var delay = TimeSpan.FromSeconds(Math.Min(300, 5 << Math.Min(claim.Attempts, 6)));
        return owned.ExecuteUpdateAsync(update => update
            .SetProperty(state => state.ClaimId, (Guid?)null)
            .SetProperty(state => state.ClaimUntil, (DateTime?)null)
            .SetProperty(state => state.NextAttemptAt, now + delay)
            .SetProperty(state => state.Attempts, claim.Attempts == int.MaxValue ? int.MaxValue : claim.Attempts + 1), ct);
    }

    internal static Task<int> ClearPendingAsync(IQueryable<WorkspaceDiskAlertState> owned, CancellationToken ct) =>
        owned.ExecuteUpdateAsync(update => update
            .SetProperty(state => state.PendingAlertId, (Guid?)null)
            .SetProperty(state => state.PendingCreatedAt, (DateTime?)null)
            .SetProperty(state => state.PendingTitle, (string?)null)
            .SetProperty(state => state.PendingDetail, (string?)null)
            .SetProperty(state => state.PendingDedupKey, (string?)null)
            .SetProperty(state => state.ClaimId, (Guid?)null)
            .SetProperty(state => state.ClaimUntil, (DateTime?)null)
            .SetProperty(state => state.NextAttemptAt, (DateTime?)null)
            .SetProperty(state => state.Attempts, 0)
            .SetProperty(state => state.CoalescedCount, 0), ct);

    public Task<int> PruneRetiredAsync(IReadOnlyList<WorkspaceDiskAlertVolume> watched, CancellationToken ct)
    {
        var runnerIds = watched.Select(volume => volume.RunnerId).ToArray();
        var paths = watched.Select(volume => volume.VolumePath).ToArray();
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "WorkspaceDiskAlertStates" AS state
            USING (
                SELECT candidate."RunnerId", candidate."VolumePath", candidate."Severity"
                FROM "WorkspaceDiskAlertStates" AS candidate
                WHERE candidate."PendingAlertId" IS NULL AND NOT EXISTS (
                    SELECT 1
                    FROM unnest({runnerIds}, {paths}) AS watched(runner_id, volume_path)
                    WHERE watched.runner_id = candidate."RunnerId"
                      AND watched.volume_path = candidate."VolumePath"
                )
                ORDER BY candidate."RunnerId", candidate."VolumePath", candidate."Severity"
                LIMIT {BatchSize}
                FOR UPDATE SKIP LOCKED
            ) AS retired
            WHERE (state."RunnerId", state."VolumePath", state."Severity")
                = (retired."RunnerId", retired."VolumePath", retired."Severity")
            """, ct);
    }
}
