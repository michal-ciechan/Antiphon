using Antiphon.Tests.Application;
using Antiphon.Tests.Review;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The outbound endpoint and bridge fixtures share a PostgreSQL server.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(AlertRoutingTests), typeof(ChannelOutboundComposedTransportTests), typeof(ChannelOutboundDeadlineTests),
            typeof(ChannelOutboundDeliveryTests), typeof(ChannelOutboundProbeModelTests), typeof(ChannelOutboundRecoveryTests),
            typeof(ChannelOutboundUnifiedCrashTests), typeof(ChannelOutboundUnifiedPathTests),
            typeof(ChannelOutboundUnifiedTransportTests), typeof(ReviewGateAskIdentityDeliveryTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();

    private static void RequireLimiter<TLimit>(params Type[] types) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var type in types)
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }
}
