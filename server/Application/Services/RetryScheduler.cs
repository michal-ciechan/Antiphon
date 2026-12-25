using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Retry and continuation timing for a card. CARD-1729 Phase 9: the schedule row is read (or created) through the
/// caller's <see cref="IRetrySchedulerStore"/>, on the caller's context, which still saves the changed row.
/// </summary>
public sealed class RetryScheduler
{
    private readonly OrchestratorSettings _settings;

    public RetryScheduler(IOptions<OrchestratorSettings> settings)
    {
        _settings = settings.Value;
    }

    public TimeSpan GetContinuationDelay() =>
        TimeSpan.FromMilliseconds(Math.Max(1, _settings.ContinuationDelayMs));

    public TimeSpan GetFailureDelay(int failureNumber)
    {
        var ordinal = Math.Max(1, failureNumber);
        var uncapped = Math.Max(1L, _settings.FailureBackoffBaseMs);
        for (var i = 1; i < ordinal; i++)
        {
            uncapped *= 2;
            if (uncapped >= _settings.FailureBackoffMaxMs)
                break;
        }

        return TimeSpan.FromMilliseconds(Math.Min(uncapped, Math.Max(1, _settings.FailureBackoffMaxMs)));
    }

    public async Task<RetrySchedule> ScheduleFailureAsync(
        IRetrySchedulerStore store,
        Guid cardId,
        string error,
        DateTime utcNow,
        CancellationToken ct) =>
        ApplyFailure(await store.GetOrCreateAsync(cardId, ct), error, utcNow);

    internal RetrySchedule ApplyFailure(RetrySchedule schedule, string error, DateTime utcNow)
    {
        schedule.AttemptCount++;
        schedule.LastAttemptAt = utcNow;
        schedule.LastError = error;
        schedule.NextRetryAt = schedule.AttemptCount >= schedule.MaxAttempts
            ? null
            : utcNow + GetFailureDelay(schedule.AttemptCount);
        return schedule;
    }

    public async Task<RetrySchedule> ScheduleContinuationAsync(
        IRetrySchedulerStore store,
        Guid cardId,
        DateTime utcNow,
        CancellationToken ct)
    {
        var schedule = await store.GetOrCreateAsync(cardId, ct);

        schedule.LastAttemptAt = utcNow;
        schedule.LastError = null;
        schedule.NextRetryAt = utcNow + GetContinuationDelay();
        return schedule;
    }
}
