using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Server.Infrastructure.Messaging;
using Antiphon.Server.Infrastructure.Notifications;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Supervision;

namespace Antiphon.Server.Composition;

/// <summary>
/// GitHub #184: review-only mode and the channel broker switch.
/// <para>
/// <c>ReviewOnly:Enabled</c> (default false) is for a host that runs the review engine with no session runner and no
/// channel broker (docker-compose.review.yml, review-standalone). The hosted services that poll a runner, or the
/// orchestrator over one, are not registered; the desktop runner is never probed; and the broker is off unless
/// <c>AntiphonMessaging:Enabled</c> is set to true. GitHub #225: with messaging on, the agent chat services
/// (<see cref="AgentChannelServices"/>) are still not started (there are no agents); <see cref="AskInboundHostedService"/>
/// reads the ask traffic (<c>/link</c>, presses, receipts) from <c>channels.inbound</c> instead.
/// </para>
/// <para>
/// <c>AntiphonMessaging:Enabled</c> (default true, or false in review-only mode) false builds no Kafka producer or
/// consumer and registers no channel delivery or bridge service. A full deployment sets neither key and keeps every
/// service it has.
/// </para>
/// </summary>
public static class ReviewOnlyComposition
{
    public const string ReviewOnlyKey = "ReviewOnly:Enabled";
    public const string MessagingKey = AntiphonMessagingOptions.SectionName + ":Enabled";

    /// <summary>Hosted services that need a session runner, or the orchestrator over one.</summary>
    internal static readonly Type[] RunnerServices =
    [
        typeof(WatchdogHostedService),
        typeof(HostStatsPollService),
        // Supervision, including capacity recovery, which it drives.
        typeof(AgentSupervisorHostedService),
        typeof(SessionHealthHostedService),
        typeof(OrchestratorTickHostedService),
        typeof(SessionReconciliationHostedService),
        typeof(SessionRunnerEventPump),
        typeof(PhoneHomeRecoveryPump),
        typeof(RunnerAlarmHostedService),
        typeof(SeatOccupancyHostedService),
        // Host-load history: the pump reads GET {runner}/host-stats/history every poll; the derived worker folds what it
        // ingested. Both are gated only by HostLoadHistory:Enabled otherwise (#184 follow-up).
        typeof(HostLoadIngestPump),
        typeof(HostLoadDerivedWorker),
        // Loops that read the runner with no session or task in hand, found by ReviewOnlyStartupCompositionTests:
        // the orchestrator instructions snapshot (runner catalogue), the subscription usage sweep and the away digest
        // (both list the runner's sessions), and the agent task dispatcher's maintenance sweeps (#184 follow-up).
        typeof(OrchestratorInstructionsHostedService),
        typeof(SubscriptionUsageMonitorHostedService),
        typeof(AwayDigestHostedService),
        typeof(AgentTaskDispatcherHostedService),
        // Needs me push counts through Attention, which lists the runner's sessions (#235).
        typeof(NeedsMePushHostedService),
        // GitHub #264: pushes runner-scope setting overrides to every connected runner each poll.
        typeof(RunnerSettingsPushService),
    ];

    /// <summary>Hosted services that need the channel broker.</summary>
    internal static readonly Type[] BrokerServices =
    [
        typeof(ChannelOutboundHostedService),
        typeof(ChannelBridgeService),
        typeof(InboundUnconsumedEventConsumer),
        typeof(AskInboundHostedService),
    ];

    /// <summary>
    /// GitHub #225: the broker services that carry agent chat (the bridge, its unconsumed-event consumer, the agent reply outbound pump).
    /// A review-only host has no agents, so they are not started even with messaging on; ask traffic is read by
    /// <see cref="AskInboundHostedService"/> instead.
    /// </summary>
    internal static readonly Type[] AgentChannelServices =
    [
        typeof(ChannelOutboundHostedService),
        typeof(ChannelBridgeService),
        typeof(InboundUnconsumedEventConsumer),
    ];

    public static bool IsReviewOnly(IConfiguration configuration) => configuration.GetValue<bool>(ReviewOnlyKey);

    public static bool IsMessagingEnabled(IConfiguration configuration) =>
        configuration.GetValue(MessagingKey, !IsReviewOnly(configuration));

    /// <summary>Runs after every other registration: removes what the two switches turn off.</summary>
    public static void ApplyAntiphonReviewOnlyMode(this WebApplicationBuilder builder) =>
        RemoveDisabledHostedServices(builder.Services, builder.Configuration);

    /// <summary>
    /// Removes the runner hosted services in review-only mode and the broker hosted services with messaging off, turns the
    /// messaging client off to match, and registers one startup line that names what was not started. Returns the names.
    /// </summary>
    internal static IReadOnlyList<string> RemoveDisabledHostedServices(IServiceCollection services, IConfiguration configuration)
    {
        var reviewOnly = IsReviewOnly(configuration);
        var messaging = IsMessagingEnabled(configuration);
        if (!reviewOnly && messaging)
            return [];

        var skipped = new HashSet<Type>();
        if (reviewOnly)
        {
            skipped.UnionWith(RunnerServices);
            skipped.UnionWith(AgentChannelServices);
        }
        if (!messaging)
        {
            skipped.UnionWith(BrokerServices);
            services.PostConfigure<AntiphonMessagingOptions>(options => options.Enabled = false);
        }

        var removed = new List<string>();
        for (var i = 0; i < services.Count;)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType == typeof(IHostedService)
                && !descriptor.IsKeyedService
                && ImplementationTypeOf(descriptor) is { } type
                && skipped.Contains(type))
            {
                removed.Add(type.Name);
                services.RemoveAt(i);
            }
            else
            {
                i++;
            }
        }

        services.AddHostedService(sp => new StartupNotice(
            sp.GetRequiredService<ILogger<StartupNotice>>(), reviewOnly, messaging, removed));
        return removed;
    }

    /// <summary>
    /// The type a non-keyed descriptor builds. A factory registration (<c>AddHostedService(sp =&gt; sp.GetRequiredService&lt;T&gt;())</c>,
    /// as the host-load pump and the runner directory are registered) keeps <c>T</c> as its delegate's return type, the
    /// same way <c>TryAddEnumerable</c> tells two factories apart. Null when nothing names it.
    /// </summary>
    internal static Type? ImplementationTypeOf(ServiceDescriptor descriptor)
    {
        if (descriptor.IsKeyedService)
            return null;
        if (descriptor.ImplementationType is { } type)
            return type;
        if (descriptor.ImplementationInstance is { } instance)
            return instance.GetType();
        return descriptor.ImplementationFactory?.GetType() is { IsGenericType: true } factory
            && factory.GetGenericArguments() is [_, var built]
            ? built
            : null;
    }

    /// <summary>One line at start for each switch that is off, instead of a warning from each service on every tick.</summary>
    internal sealed class StartupNotice(ILogger<StartupNotice> logger, bool reviewOnly, bool messaging, IReadOnlyList<string> removed)
        : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (reviewOnly)
                logger.LogInformation(
                    "Review-only mode (ReviewOnly:Enabled): no session runner; runner services not started: {Services}",
                    string.Join(", ", removed.Where(name => RunnerServices.Any(type => type.Name == name))));
            if (reviewOnly && messaging && removed.Any(name => AgentChannelServices.Any(type => type.Name == name)))
                logger.LogInformation(
                    "Review-only mode: no agent chat; not started: {Services} (ask traffic is read by AskInboundHostedService)",
                    string.Join(", ", removed.Where(name => AgentChannelServices.Any(type => type.Name == name))));
            if (!messaging)
                logger.LogInformation(
                    "Antiphon messaging disabled (AntiphonMessaging:Enabled is false): no Kafka producer or consumer; not started: {Services}",
                    string.Join(", ", removed.Where(name => BrokerServices.Any(type => type.Name == name))));
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
