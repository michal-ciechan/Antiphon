using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelAlertStore(AppDbContext db) : IChannelAlertStore
{
    public Task<Alert?> FindAlertAsync(Guid id, CancellationToken ct) =>
        db.Alerts.AsNoTracking().FirstOrDefaultAsync(alert => alert.Id == id, ct);

    public Task<ChatChannel?> FindSinkAsync(Guid id, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().FirstOrDefaultAsync(channel => channel.Id == id, ct);

    public Task<Guid[]> ListEligibleSinksAsync(AlertSeverity severity, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .Where(channel => channel.AlertMinSeverity != null && severity >= channel.AlertMinSeverity)
            .Select(channel => channel.Id)
            .ToArrayAsync(ct);

    public async Task<Alert[]> ListPendingCriticalAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct)
    {
        const int batchSize = 128;
        var critical = db.Alerts.AsNoTracking()
            .Where(alert => alert.RoutedAt == null && alert.Severity == AlertSeverity.Critical
                && alert.Source == source && alert.DedupKey.StartsWith(keyPrefix));
        // A ledger entry retains its alert past normal age retention. Start from the pending
        // index so old disk alerts can join a bounded digest without searching alert history.
        var pending = db.WorkspaceDiskAlertStates.AsNoTracking().Where(state => state.PendingAlertId != null);
        var durable = await (from state in pending
                             where state.Severity == AlertSeverity.Critical && state.NextAttemptAt != null
                             join alert in critical on state.PendingAlertId equals (Guid?)alert.Id
                             orderby state.NextAttemptAt, alert.Id
                             select alert).Take(16).ToArrayAsync(ct);
        var legacy = await critical.Where(alert => alert.CreatedAt >= cut
                && !pending.Any(state => state.PendingAlertId == alert.Id))
            .OrderBy(alert => alert.CreatedAt).ThenBy(alert => alert.Id)
            .Take(batchSize - durable.Length).ToArrayAsync(ct);
        return [..durable, ..legacy];
    }

    public Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct)
    {
        var exemplar = db.Alerts.Where(alert => alert.Id == id);
        return routedAt is null
            ? exemplar.ExecuteUpdateAsync(update => update.SetProperty(alert => alert.SuppressedCount, suppressedCount), ct)
            : exemplar.ExecuteUpdateAsync(update => update
                .SetProperty(alert => alert.RoutedAt, routedAt)
                .SetProperty(alert => alert.SuppressedCount, suppressedCount), ct);
    }

    public async Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Capture locks the ledger before touching Alerts. Take the same lock order
        // here so attaching a fallback alert cannot deadlock broker acknowledgement.
        var pending = db.WorkspaceDiskAlertStates.Where(state => state.Severity == AlertSeverity.Critical
            && state.PendingAlertId.HasValue && ids.Contains(state.PendingAlertId.Value)
            && db.Alerts.Any(alert => alert.Id == state.PendingAlertId));
        await WorkspaceDiskAlertStore.ClearPendingAsync(pending, ct);
        await db.Alerts.Where(alert => ids.Contains(alert.Id) && alert.RoutedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(alert => alert.RoutedAt, routedAt), ct);
        await transaction.CommitAsync(ct);
    }
}
