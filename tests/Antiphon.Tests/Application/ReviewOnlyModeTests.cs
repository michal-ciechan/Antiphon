using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Server.Infrastructure.Messaging;
using Antiphon.Server.Infrastructure.Supervision;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// GitHub #184: a review-only host (ReviewOnly:Enabled) registers no runner or broker hosted service, and
// AntiphonMessaging:Enabled false builds no Kafka client. A host that sets neither keeps every service.
[Category("Unit")]
public sealed class ReviewOnlyModeTests
{
    [Test]
    public void A_host_that_sets_neither_switch_keeps_every_hosted_service()
    {
        var settings = new Dictionary<string, string?>();
        var services = Host(settings);

        ReviewOnlyComposition.RemoveDisabledHostedServices(services, Config(settings)).ShouldBeEmpty();

        Hosted(services).ShouldBe(AllHosted, ignoreOrder: true);
        services.ShouldNotContain(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory != null,
            "no startup notice without a switch");
    }

    [Test]
    public async Task Review_only_removes_the_runner_and_broker_services_and_turns_messaging_off()
    {
        var settings = new Dictionary<string, string?> { ["ReviewOnly:Enabled"] = "true" };
        var services = Host(settings);

        var removed = ReviewOnlyComposition.RemoveDisabledHostedServices(services, Config(settings));

        removed.ShouldBe(AllHosted.Where(t => t != typeof(KeptReviewService)).Select(t => t.Name).ToArray(), ignoreOrder: true);
        Hosted(services).ShouldBe(new[] { typeof(KeptReviewService) }, ignoreOrder: true);
        await using var provider = services.BuildServiceProvider();
        provider.GetServices<IHostedService>().Select(s => s.GetType().Name).ToArray()
            .ShouldBe(new[] { nameof(KeptReviewService), nameof(ReviewOnlyComposition.StartupNotice) }, ignoreOrder: true);
        await AssertMessagingOffAsync(provider);
    }

    [Test]
    public void Review_only_removes_a_runner_service_registered_through_a_factory()
    {
        // #184 follow-up: the host-load pump is registered as AddHostedService(sp => sp.GetRequiredService<HostLoadIngestPump>()).
        var settings = new Dictionary<string, string?> { ["ReviewOnly:Enabled"] = "true" };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHostedService(_ => new KeptReviewService());
        services.AddHostedService(_ => (HostLoadIngestPump)null!);
        services.AddAntiphonMessaging(Config(settings));

        var removed = ReviewOnlyComposition.RemoveDisabledHostedServices(services, Config(settings));

        removed.ShouldBe(new[] { nameof(HostLoadIngestPump) });
        services.Where(d => d.ServiceType == typeof(IHostedService)).Select(ReviewOnlyComposition.ImplementationTypeOf)
            .ShouldBe(new[] { typeof(KeptReviewService), typeof(ReviewOnlyComposition.StartupNotice) }, ignoreOrder: true);
    }

    [Test]
    public async Task Review_only_with_messaging_on_reads_ask_traffic_and_starts_no_agent_chat_service()
    {
        // GitHub #225: the broker stays on for asks; the agent chat services (bridge, outbound pump, unconsumed consumer) do not start.
        var settings = new Dictionary<string, string?> { ["ReviewOnly:Enabled"] = "true", ["AntiphonMessaging:Enabled"] = "true" };
        var services = Host(settings);

        var removed = ReviewOnlyComposition.RemoveDisabledHostedServices(services, Config(settings));

        Hosted(services).ShouldBe(new[] { typeof(AskInboundHostedService), typeof(KeptReviewService) }, ignoreOrder: true);
        removed.ShouldBe(ReviewOnlyComposition.RunnerServices.Concat(ReviewOnlyComposition.AgentChannelServices).Select(t => t.Name).ToArray(),
            ignoreOrder: true);
        ReviewOnlyComposition.AgentChannelServices.ShouldBe(
            new[] { typeof(ChannelBridgeService), typeof(ChannelOutboundHostedService), typeof(InboundUnconsumedEventConsumer) }, ignoreOrder: true);

        var log = new LinesLogger();
        await new ReviewOnlyComposition.StartupNotice(log, reviewOnly: true, messaging: true, removed).StartAsync(CancellationToken.None);
        log.Lines[1].ShouldBe("Information: Review-only mode: no agent chat; not started: ChannelOutboundHostedService, ChannelBridgeService, "
            + "InboundUnconsumedEventConsumer (ask traffic is read by AskInboundHostedService)");
    }

    [Test]
    public async Task Messaging_off_alone_removes_only_the_broker_services()
    {
        var settings = new Dictionary<string, string?> { ["AntiphonMessaging:Enabled"] = "false" };
        var services = Host(settings);

        var removed = ReviewOnlyComposition.RemoveDisabledHostedServices(services, Config(settings));

        removed.ShouldBe(ReviewOnlyComposition.BrokerServices.Select(t => t.Name).ToArray(), ignoreOrder: true);
        Hosted(services).ShouldBe(ReviewOnlyComposition.RunnerServices.Append(typeof(KeptReviewService)).ToArray(), ignoreOrder: true);
        await using var provider = services.BuildServiceProvider();
        await AssertMessagingOffAsync(provider);
    }

    [Test]
    public async Task The_startup_notice_logs_one_line_per_switch()
    {
        var log = new LinesLogger();
        var notice = new ReviewOnlyComposition.StartupNotice(log, reviewOnly: true, messaging: false,
            new[] { nameof(WatchdogHostedService), nameof(ChannelOutboundHostedService) });

        await notice.StartAsync(CancellationToken.None);

        log.Lines.Count.ShouldBe(2);
        log.Lines[0].ShouldBe("Information: Review-only mode (ReviewOnly:Enabled): no session runner; runner services not started: WatchdogHostedService");
        log.Lines[1].ShouldBe("Information: Antiphon messaging disabled (AntiphonMessaging:Enabled is false): no Kafka producer or consumer; not started: ChannelOutboundHostedService");
    }

    private static async Task AssertMessagingOffAsync(IServiceProvider provider)
    {
        var producer = provider.GetRequiredService<IAntiphonMessagingProducer>();
        producer.ShouldNotBeOfType<KafkaAntiphonMessagingProducer>();
        var refused = await Should.ThrowAsync<InvalidOperationException>(() => producer.SendAsync(
            new Antiphon.Messaging.ChannelReply { Channel = "telegram", ConversationId = "1", Text = "hi" }));
        refused.Message.ShouldContain("AntiphonMessaging:Enabled");

        var consumer = provider.GetRequiredService<IAntiphonMessagingConsumer>();
        consumer.ShouldNotBeOfType<KafkaAntiphonMessagingConsumer>();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var received = 0;
        var cancelled = false;
        try
        {
            await foreach (var _ in consumer.ConsumeAsync(cancel.Token))
                received++;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        received.ShouldBe(0);
        cancelled.ShouldBeTrue("a disabled consumer waits for cancellation instead of ending, so a consuming loop does not spin");
    }

    private static readonly Type[] AllHosted = ReviewOnlyComposition.RunnerServices
        .Concat(ReviewOnlyComposition.BrokerServices).Append(typeof(KeptReviewService)).ToArray();

    /// <summary>The hosted services as the host registers them (type registrations), plus the messaging client.</summary>
    private static ServiceCollection Host(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        foreach (var type in AllHosted)
            services.AddSingleton(typeof(IHostedService), type);
        services.AddAntiphonMessaging(Config(settings));
        return services;
    }

    private static Type[] Hosted(IServiceCollection services) =>
        services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType is not null)
            .Select(d => d.ImplementationType!).ToArray();

    private static IConfiguration Config(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private sealed class KeptReviewService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class LinesLogger : ILogger<ReviewOnlyComposition.StartupNotice>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(logLevel + ": " + formatter(state, exception));
    }
}

// GitHub #184: a loop's repeated failures collapse after the first of each kind; a success ends the streak.
[Category("Unit")]
public sealed class FailureStreakTests
{
    [Test]
    public void The_first_failure_of_each_kind_is_full_then_repeats_are_quiet_until_the_window_passes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var streak = new FailureStreak(time, TimeSpan.FromMinutes(5));
        var refused = new HttpRequestException("Connection refused (127.0.0.1:1)");
        var open = new InvalidOperationException("The circuit is now open");

        streak.Fail(refused).ShouldBe(FailureStreakLog.Full);
        time.Advance(TimeSpan.FromSeconds(10));
        streak.Fail(open).ShouldBe(FailureStreakLog.Full, "a second kind is logged once in full");
        for (var tick = 0; tick < 20; tick++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            streak.Fail(tick % 2 == 0 ? refused : open).ShouldBe(FailureStreakLog.Quiet, $"tick {tick}");
        }

        time.Advance(TimeSpan.FromMinutes(5));
        streak.Fail(new HttpRequestException("wrapper", refused)).ShouldBe(FailureStreakLog.Summary,
            "the innermost exception is the kind, so a wrapped refusal is a repeat");
        streak.Failures.ShouldBe(23);
        streak.LastReason.ShouldBe("HttpRequestException: Connection refused (127.0.0.1:1)");
        streak.Fail(refused).ShouldBe(FailureStreakLog.Quiet);
    }

    [Test]
    public void A_success_ends_the_streak_and_reports_its_length_once()
    {
        var streak = new FailureStreak(new FakeTimeProvider(), TimeSpan.FromMinutes(5));
        streak.Succeed().ShouldBe(0, "no streak, nothing to log");

        streak.Fail(new TimeoutException("slow"));
        streak.Fail(new TimeoutException("slow"));
        streak.Succeed().ShouldBe(2);
        streak.Succeed().ShouldBe(0);
        streak.Fail(new TimeoutException("slow")).ShouldBe(FailureStreakLog.Full, "a new streak logs its first failure again");
    }
}
