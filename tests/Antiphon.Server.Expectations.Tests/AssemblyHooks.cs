using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The watchdog reads every directive of its database, and the delivery classes run one at a time under their key.
    // No class starts a process or reaches git, so this project has no process limiter.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context) => WebTestAssemblyBootstrap.InitializeAsync(context);

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
