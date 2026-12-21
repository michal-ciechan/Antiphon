using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IChannelAlertStore
{
    Task<Alert?> FindAlertAsync(Guid id, CancellationToken ct);
    Task<ChatChannel?> FindSinkAsync(Guid id, CancellationToken ct);
    Task<Guid[]> ListEligibleSinksAsync(AlertSeverity severity, CancellationToken ct);
    Task<Alert[]> ListPendingDiskAlertsAsync(DateTime cut, string source, string keyPrefix, CancellationToken ct);

    /// <summary>A null routed time updates only the suppression count.</summary>
    Task StampExemplarAsync(Guid id, int suppressedCount, DateTime? routedAt, CancellationToken ct);

    Task StampRecoveredAsync(Guid[] ids, DateTime routedAt, CancellationToken ct);
}
