using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the retry-schedule row behind <c>RetryScheduler</c>.</summary>
public interface IRetrySchedulerStore
{
    /// <summary>
    /// The card's tracked retry schedule, created and saved first when it has none (a duplicate-key race reads the
    /// winner's row instead), exactly as <c>OrchestratorStore.GetOrCreateRetryScheduleAsync</c>.
    /// </summary>
    Task<RetrySchedule> GetOrCreateAsync(Guid cardId, CancellationToken ct);
}
