using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ISubscriptionQuotaObservationStore
{
    Task<IReadOnlyDictionary<Guid, DateTime>> LatestSlotsAsync(
        IReadOnlyList<CodexQuotaEnrollment> enrollments, CancellationToken ct);

    Task<bool> TryRecordAsync(SubscriptionQuotaObservation observation, CancellationToken ct);
}
