using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The recovery classes are most of the time here, and their NotInParallel key runs them one at a time. A cap of four was
    // not faster. No class starts a process, so none needs a limiter.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    // RemoteControlRecoveryHarness uses the bridge queue.
    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context) =>
        WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
