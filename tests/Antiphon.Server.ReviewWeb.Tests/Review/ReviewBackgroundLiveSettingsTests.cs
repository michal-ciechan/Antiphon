using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2493: Review:Polling and Review:Triggers are live. The poller and the Kafka trigger consumer keep running while they are off and
/// read their settings every tick, so turning them on (or moving the consumer to another broker) needs no restart. The options object
/// stands in for the live options: each service reads <c>.Value</c> every tick, so a change to it is what an override does. No network:
/// the poller's repository fails at its first service and the consumer's broker address refuses connections.
/// </summary>
[Category("Unit")]
public sealed class ReviewBackgroundLiveSettingsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Test]
    public async Task A_poller_started_off_runs_a_pass_on_the_next_tick_once_enabled()
    {
        var settings = new ReviewPollingSettings { Enabled = false, Repos = [new() { Repo = "example-org/example-repo" }] };
        var state = new ReviewPollingState();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        using var poller = new ReviewPoller(scopes, state, Options.Create(settings), clock, NullLogger<ReviewPoller>.Instance);
        using var stop = new CancellationTokenSource(Wait * 2);

        await poller.StartAsync(stop.Token);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50));
                clock.Advance(ReviewPoller.IntervalRecheck);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            state.ToDto(settings).LastPass.ShouldBeNull("while Review:Polling:Enabled is off no timed pass runs");

            settings.Enabled = true;
            await Until(() => state.ToDto(settings).LastPass is not null, () => clock.Advance(ReviewPoller.IntervalRecheck));
            var pass = state.ToDto(settings).LastPass.ShouldNotBeNull("the next tick after Enabled is turned on runs a pass");
            pass.Trigger.ShouldBe("timer");
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task A_kafka_consumer_started_off_reports_its_missing_broker_on_the_next_tick_once_enabled()
    {
        var triggers = new ReviewTriggerSettings();
        var (consumer, health, clock) = Consumer(triggers);
        using var stop = new CancellationTokenSource(Wait * 2);

        await consumer.StartAsync(stop.Token);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            health.LastError.ShouldBeNull("while Review:Triggers:Kafka:Enabled is off the consumer does nothing");

            triggers.Kafka.Enabled = true;
            await Until(() => health.LastError is not null, () => clock.Advance(TimeSpan.FromSeconds(30)));
            health.LastError.ShouldBe("Review:Triggers:Kafka needs BootstrapServers and Topic");
            health.Running.ShouldBeFalse();
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    [Test]
    public async Task A_running_kafka_consumer_reconnects_when_its_broker_changes_and_not_when_a_timing_key_does()
    {
        var triggers = new ReviewTriggerSettings
        {
            Kafka = new() { Enabled = true, BootstrapServers = "127.0.0.1:1", Topic = "review-triggers-2493" },
        };
        var (consumer, health, clock) = Consumer(triggers);
        using var stop = new CancellationTokenSource(Wait * 3);

        await consumer.StartAsync(stop.Token);
        try
        {
            await Until(() => health.Running, () => clock.Advance(TimeSpan.FromSeconds(30)));
            var first = health.Generation;

            triggers.Kafka.MissGraceSeconds = 600;
            triggers.Kafka.PollingWhenHealthySeconds = 1800;
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            health.Generation.ShouldBe(first, "a timing key is read where it is used; the connection stays");

            triggers.Kafka.BootstrapServers = "127.0.0.1:2";
            await Until(() => health.Generation > first && health.Running, () => clock.Advance(TimeSpan.FromSeconds(30)));
            health.Generation.ShouldBeGreaterThan(first, "a new broker address reconnects the consumer on its next tick");

            triggers.Kafka.Enabled = false;
            await Until(() => !health.Running, () => clock.Advance(TimeSpan.FromSeconds(30)));
            health.Running.ShouldBeFalse("turning the consumer off stops it on its next tick");
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    /// <summary>
    /// CARD-2493 Review D-2: an override that cannot bind (Review:Polling:Enabled=yes; the settings API accepts it when no other source
    /// sets the key) makes the options monitor throw from the per-tick read. The running poller must survive it on the last good value
    /// and take the next valid value on a later tick, instead of faulting ExecuteAsync and stopping the host.
    /// </summary>
    [Test]
    public async Task C2493_a_running_poller_survives_an_override_that_cannot_bind_and_takes_the_next_valid_value()
    {
        var source = new DatabaseSettingsSource(enabled: false);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Review:Polling:Repos:0:Repo"] = "example-org/example-repo" })
            .Add(source)
            .Build();
        var services = new ServiceCollection().AddLogging();
        services.Configure<ReviewPollingSettings>(configuration.GetSection(ReviewPollingSettings.SectionName));
        services.AddLiveOptions<ReviewPollingSettings>();
        await using var provider = services.BuildServiceProvider();
        var live = provider.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var state = new ReviewPollingState();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        using var poller = new ReviewPoller(scopes, state, live, clock, NullLogger<ReviewPoller>.Instance);
        using var stop = new CancellationTokenSource(Wait * 2);

        await poller.StartAsync(stop.Token);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            source.Provider.Apply([new SettingOverrideRow("Review:Polling:Enabled", "yes")]).ShouldBeTrue();
            for (var i = 0; i < 3; i++)
            {
                clock.Advance(ReviewPoller.IntervalRecheck);
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            poller.ExecuteTask.ShouldNotBeNull();
            poller.ExecuteTask.IsCompleted.ShouldBeFalse(
                $"an override that cannot bind must not end the loop: {poller.ExecuteTask.Exception?.GetBaseException().Message}");
            live.Value.Enabled.ShouldBeFalse("the last good value stays in use");
            state.ToDto(live.Value).LastPass.ShouldBeNull();

            source.Provider.Apply([new SettingOverrideRow("Review:Polling:Enabled", "true")]).ShouldBeTrue();
            await Until(() => state.ToDto(live.Value).LastPass is not null, () => clock.Advance(ReviewPoller.IntervalRecheck));
            state.ToDto(live.Value).LastPass.ShouldNotBeNull("the next valid value applies on a later tick");
            poller.ExecuteTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            await poller.StopAsync(CancellationToken.None);
        }
    }

    private static (ReviewKafkaTriggerConsumer Consumer, ReviewTriggerHealth Health, FakeTimeProvider Clock) Consumer(ReviewTriggerSettings triggers)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
        var polling = Options.Create(new ReviewPollingSettings());
        var health = new ReviewTriggerHealth(Options.Create(triggers), polling, clock);
        var dispatcher = new ReviewTriggerDispatcher(new NoActions(), health, NullLogger<ReviewTriggerDispatcher>.Instance);
        var consumer = new ReviewKafkaTriggerConsumer(Options.Create(triggers), polling, new ConfigurationBuilder().Build(), dispatcher, health,
            NullLogger<ReviewKafkaTriggerConsumer>.Instance);
        return (consumer, health, clock);
    }

    /// <summary>Waits (real time, bounded) for <paramref name="done"/>, nudging the fake clock between looks.</summary>
    private static async Task Until(Func<bool> done, Action nudge)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!done() && DateTime.UtcNow < deadline)
        {
            nudge();
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }

    private sealed class NoActions : IReviewTriggerActions
    {
        public Task<ReviewTriggerRoute?> RouteAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct) =>
            Task.FromResult<ReviewTriggerRoute?>(null);

        public Task ApplyAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task PollAllAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
