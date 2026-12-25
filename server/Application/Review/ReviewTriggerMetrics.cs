using System.Diagnostics.Metrics;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #321: the review trigger meter. <c>antiphon.review.triggers.handle_duration</c> is the consumer's time per event by event
/// type (with #322 the decision and hand-over, not the refresh); the gauges read the watched health: the consumer's lag and the
/// refresh workers' waiting and running items and the age of the oldest waiting one.
/// </summary>
public static class ReviewTriggerMetrics
{
    public const string MeterName = "Antiphon.Review.Triggers";

    private static readonly Meter Meter = new(MeterName);
    private static ReviewTriggerHealth? _health;

    internal static readonly Histogram<double> HandleDuration = Meter.CreateHistogram<double>(
        "antiphon.review.triggers.handle_duration", "s", "Time the trigger consumer spent on one event, by event type.");

    static ReviewTriggerMetrics()
    {
        Meter.CreateObservableGauge("antiphon.review.triggers.lag", () => Volatile.Read(ref _health)?.Lag ?? 0L,
            "{message}", "Messages on the trigger topic the consumer has not read yet.");
        Meter.CreateObservableGauge("antiphon.review.triggers.refresh_waiting", () => Refresh()?.Waiting ?? 0,
            "{item}", "Refreshes waiting for a worker.");
        Meter.CreateObservableGauge("antiphon.review.triggers.refresh_running", () => Refresh()?.Running ?? 0,
            "{item}", "Refreshes running now.");
        Meter.CreateObservableGauge("antiphon.review.triggers.refresh_oldest_waiting", () => Refresh()?.OldestWaitingSeconds ?? 0d,
            "s", "How long the oldest waiting refresh has waited.");
    }

    /// <summary>The health the gauges read (the server's one; the last one watched wins).</summary>
    public static void Watch(ReviewTriggerHealth health) => Volatile.Write(ref _health, health);

    private static ReviewRefreshQueueDto? Refresh() => Volatile.Read(ref _health)?.Refreshes?.ToDto();
}
