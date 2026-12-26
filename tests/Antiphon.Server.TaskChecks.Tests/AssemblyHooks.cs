using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The sweep reads every open task of its database, and most classes run alone anyway (NotInParallel).
    // The tasks work in temporary folders that are no repositories and no class starts a process, so there is no process limiter.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context) => WebTestAssemblyBootstrap.InitializeAsync(context);

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
