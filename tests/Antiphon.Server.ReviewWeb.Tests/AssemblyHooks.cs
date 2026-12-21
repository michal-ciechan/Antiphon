using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Each web fixture boots Program and its background services against a clone on the
    // same PostgreSQL server. The ReviewEndToEnd key excludes only its own members.
    // Keep unrelated hosts from starving the workflow executor on high-core machines.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context) =>
        WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
