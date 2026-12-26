using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // A supervisor tick sweeps every always-on agent of its database, so most classes are NotInParallel without a key.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: this case waits on a real child process.
        const string childCase = nameof(PermissionWaitTests.C1518_RealChildAndOtherClocksRemainBounded);
        if (!Attribute.IsDefined(typeof(PermissionWaitTests).GetMethod(childCase)!, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
            throw new InvalidOperationException($"{nameof(PermissionWaitTests)}.{childCase} must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
