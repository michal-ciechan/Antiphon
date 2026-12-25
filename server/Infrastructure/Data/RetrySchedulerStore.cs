using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RetrySchedulerStore(AppDbContext db) : IRetrySchedulerStore
{
    public Task<RetrySchedule> GetOrCreateAsync(Guid cardId, CancellationToken ct) =>
        OrchestratorStore.GetOrCreateRetryScheduleAsync(db, cardId, ct);
}
