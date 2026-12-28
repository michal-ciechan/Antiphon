using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The recovery classes are most of the time here, and their NotInParallel key runs them one at a time. A cap of four was
    // not faster.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    // RemoteControlRecoveryHarness uses the bridge queue.
    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: this class starts a session runtime with a pty host.
        if (!Attribute.IsDefined(typeof(RemoteControlRecoveryPtyIntegrationTests), typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
            throw new InvalidOperationException($"{nameof(RemoteControlRecoveryPtyIntegrationTests)} must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
