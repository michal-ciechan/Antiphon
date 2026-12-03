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

    public Task<Alert[]> ListPendingCriticalAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct) =>
        db.Alerts.AsNoTracking()
            .Where(alert => alert.RoutedAt == null && alert.CreatedAt >= cut && alert.Severity == AlertSeverity.Critical
                && alert.Source == source && alert.DedupKey.StartsWith(keyPrefix))
            .OrderBy(alert => alert.CreatedAt).ThenBy(alert => alert.Id).Take(128).ToArrayAsync(ct);

    public Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct)
    {
        var exemplar = db.Alerts.Where(alert => alert.Id == id);
        return routedAt is null
            ? exemplar.ExecuteUpdateAsync(update => update.SetProperty(alert => alert.SuppressedCount, suppressedCount), ct)
            : exemplar.ExecuteUpdateAsync(update => update
                .SetProperty(alert => alert.RoutedAt, routedAt)
                .SetProperty(alert => alert.SuppressedCount, suppressedCount), ct);
    }

    public Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct) =>
        db.Alerts.Where(alert => ids.Contains(alert.Id) && alert.RoutedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(alert => alert.RoutedAt, routedAt), ct);
}
