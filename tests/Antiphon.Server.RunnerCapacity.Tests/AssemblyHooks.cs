using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Four, the width of TerminalSeatReleaseLimit: TerminalRunnerSeatReleaseTests holds about half of the project's test
    // time (39 cases, each on its own database schema) and is the only class that starts git, under that limiter. Three runs
    // each: 133 to 225 s at four, 236 to 247 s at one.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context) => WebTestAssemblyBootstrap.InitializeAsync(context);

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
