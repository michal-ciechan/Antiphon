using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Most cases own a database, and the pty cases wait for each other in the strict lane. Several classes without a schema of
    // their own keep their NotInParallel keys.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: these classes start a pty host, a fake agent, a worker or a web host.
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentSessionServiceIntegrationTests), typeof(CodexStartupDeliveryTests), typeof(SessionGenerationExitTests),
            typeof(SessionMessageQueueGrokPtyIntegrationTests), typeof(SessionMessageQueuePtyIntegrationTests),
            typeof(SessionQueueReceiptPlumbingTests), typeof(SessionRunnerEventPumpTests), typeof(SessionRuntimeActionDeferralTests),
            typeof(SessionRuntimeActionLogVolumeTests), typeof(SessionRuntimeActionRoutingTests),
            typeof(SessionRuntimeActionTemporaryBlockTests), typeof(WorkerModeTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, TestWorkerModes.Modes.RunRequestedAsync, WebTestAssemblyBootstrap.WarmBridgeModel);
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
