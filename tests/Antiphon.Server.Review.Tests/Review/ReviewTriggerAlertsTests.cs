using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #321: the operator hears when review triggers fall behind: an unhealthy consumer, a lag over the threshold, an old newest
/// message while messages wait, or (#322) a refresh backlog; once it has held for <c>ForMinutes</c>, one notice, and one recovery
/// notice when it clears. A short blip, Kafka triggers off or the watch off say nothing.
/// </summary>
[Category("Unit")]
public sealed class ReviewTriggerAlertsTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private static ReviewTriggerStatusDto Status(bool healthy = true, long lag = 0, DateTime? produced = null, ReviewRefreshQueueDto? refresh = null,
        bool enabled = true, string? error = null) =>
        new(enabled, healthy, !enabled ? "off" : healthy ? "healthy" : "unhealthy", T0, T0, lag, error, 0, new Dictionary<int, long>(), null, null,
            new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int>(), 3600, 0, 0, 0, 0, refresh, produced);

    private static ReviewRefreshQueueDto Backlog(int waiting, double oldestSeconds, bool backlogged) =>
        new(4, 4, 4, waiting, waiting + 4, T0, oldestSeconds, backlogged, 10, 0, 0, 0, 1.5, 9, 1);

    [Test]
    public void C321_behind_for_the_set_minutes_sends_one_notice_and_catching_up_one_recovery()
    {
        var alerts = new ReviewTriggerAlerts();
        var settings = new ReviewTriggerAlertSettings();
        var behind = Status(healthy: false, lag: 3_102, produced: T0.AddMinutes(-23));
        for (var minute = 0; minute < 15; minute++)
            alerts.Observe(behind, settings, T0.AddMinutes(minute)).ShouldBeNull($"minute {minute}: not yet behind for 15 minutes");

        var notice = alerts.Observe(behind, settings, T0.AddMinutes(15)).ShouldNotBeNull();
        notice.Recovered.ShouldBeFalse();
        notice.BehindSince.ShouldBe(T0);
        notice.Text.ShouldStartWith("Review triggers are behind (for 15 min): the Kafka consumer is unhealthy; 3,102 messages waiting; ");
        notice.Reasons.ShouldContain("the newest message consumed is 38 min old");
        alerts.Observe(behind, settings, T0.AddMinutes(16)).ShouldBeNull("one notice while it stays behind");

        var recovered = alerts.Observe(Status(), settings, T0.AddMinutes(42)).ShouldNotBeNull();
        recovered.Recovered.ShouldBeTrue();
        recovered.Text.ShouldBe("Review triggers caught up after 42 min: 0 messages waiting, consumer healthy.");
        alerts.Observe(Status(), settings, T0.AddMinutes(43)).ShouldBeNull("one recovery notice");
    }

    [Test]
    public void C321_a_short_blip_kafka_off_or_the_watch_off_says_nothing()
    {
        var settings = new ReviewTriggerAlertSettings { ForMinutes = 5 };
        var blip = new ReviewTriggerAlerts();
        for (var minute = 0; minute < 4; minute++)
            blip.Observe(Status(healthy: false), settings, T0.AddMinutes(minute)).ShouldBeNull();
        blip.Observe(Status(), settings, T0.AddMinutes(4)).ShouldBeNull("no notice went out, so no recovery either");
        blip.Observe(Status(healthy: false), settings, T0.AddMinutes(5)).ShouldBeNull("behind again starts the count again");

        var off = new ReviewTriggerAlerts();
        for (var minute = 0; minute <= 30; minute += 5)
            off.Observe(Status(healthy: false, enabled: false, lag: 9_000), settings, T0.AddMinutes(minute)).ShouldBeNull("Kafka triggers off");

        var quiet = new ReviewTriggerAlerts();
        var watchOff = new ReviewTriggerAlertSettings { Enabled = false, ForMinutes = 5 };
        for (var minute = 0; minute <= 30; minute += 5)
            quiet.Observe(Status(healthy: false), watchOff, T0.AddMinutes(minute)).ShouldBeNull("the watch is off");
    }

    [Test]
    public void C321_what_counts_as_behind()
    {
        var settings = new ReviewTriggerAlertSettings();
        var now = T0;
        ReviewTriggerAlerts.Reasons(Status(), settings, now).ShouldBeEmpty();
        ReviewTriggerAlerts.Reasons(Status(lag: 500), settings, now).ShouldBeEmpty("at the threshold is not over it");
        ReviewTriggerAlerts.Reasons(Status(lag: 501), settings, now).ShouldBe(["501 messages waiting"]);
        ReviewTriggerAlerts.Reasons(Status(lag: 1, produced: now.AddMinutes(-11)), settings, now)
            .ShouldBe(["the newest message consumed is 11 min old"]);
        ReviewTriggerAlerts.Reasons(Status(lag: 0, produced: now.AddMinutes(-60)), settings, now)
            .ShouldBeEmpty("an old newest message with nothing waiting is a quiet topic");
        ReviewTriggerAlerts.Reasons(Status(refresh: Backlog(8, 360, backlogged: true)), settings, now)
            .ShouldBe(["8 refreshes waiting, the oldest 6 min"]);
        ReviewTriggerAlerts.Reasons(Status(refresh: Backlog(8, 30, backlogged: false)), settings, now).ShouldBeEmpty();
        ReviewTriggerAlerts.Reasons(Status(healthy: false, error: "SASL authentication failed"), settings, now)
            .ShouldBe(["the Kafka consumer is unhealthy (SASL authentication failed)"]);
        ReviewTriggerAlerts.Reasons(Status(lag: 600), new ReviewTriggerAlertSettings { LagMessages = 1_000 }, now).ShouldBeEmpty();
    }

    [Test]
    public async Task C321_the_worker_reads_the_live_health_and_raises_the_notice_once()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(T0));
        var triggers = new ReviewTriggerSettings { Alert = new ReviewTriggerAlertSettings { ForMinutes = 5 } };
        triggers.Kafka.Enabled = true;
        var health = new ReviewTriggerHealth(Options.Create(triggers), Options.Create(new ReviewPollingSettings()), clock);
        await using var services = new ServiceCollection().AddScoped<ReviewSystemViewer>().BuildServiceProvider();
        var worker = new ReviewTriggerAlertWorker(health, Options.Create(triggers), Options.Create(new ReviewSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<ReviewTriggerAlertWorker>.Instance);

        (await worker.TickAsync(default)).ShouldBeNull("the consumer has only just been seen stopped");
        clock.Advance(TimeSpan.FromMinutes(5));
        var alert = (await worker.TickAsync(default)).ShouldNotBeNull();
        alert.Text.ShouldBe("Review triggers are behind (for 5 min): the Kafka consumer is stopped. New PRs and pushes are picked up late until this clears.");
        clock.Advance(TimeSpan.FromMinutes(1));
        (await worker.TickAsync(default)).ShouldBeNull("one notice while it stays behind");
    }
}
